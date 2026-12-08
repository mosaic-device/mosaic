using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mosaic.Device.V1;
using Mosaic.Server.Data;
using Mosaic.Server.Devices;
using Mosaic.Server.Integrations;
using Mosaic.Server.Tests.Devices;

namespace Mosaic.Server.Tests.GitHub;

public sealed class GitHubIntegrationTests
{
    private const string Path = "/api/integrations/github";
    private const string SecretCode = "private-device-code";
    private const string Token = "synthetic-access-token";

    [Fact]
    public async Task RoutesUseAdminSessionOriginAndExactIntegrationId()
    {
        await using var factory = Factory(new Script());
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(client, HttpMethod.Get, Path, null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(client, HttpMethod.Post, Path + "/connect", null, "https://other.test")).Status);
        var session = await factory.SignInAsync();
        var list = await Call(client, HttpMethod.Get, "/api/integrations", session);
        Assert.Equal("not_connected", Assert.Single(list.Body.GetProperty("integrations").EnumerateArray()).GetProperty("status").GetString());
        var unknown = await Call(client, HttpMethod.Post, "/api/integrations/GitHub/connect", session);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal("integration_not_found", unknown.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task DeviceLoginSurvivesRestartAndDisconnectRevokesWithoutAuthorization()
    {
        var script = new Script();
        script.Add((request, _) =>
        {
            Assert.Equal("/login/device/code", request.RequestUri!.AbsolutePath);
            return CodeAsync(request);
        });
        script.Add((request, _) => TokenAsync(request, "token-pending.json"));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((request, _) =>
        {
            Assert.Equal("/user", request.RequestUri!.AbsolutePath);
            Assert.Equal(Token, request.Headers.Authorization!.Parameter);
            return Task.FromResult(Json(HttpStatusCode.OK, """{"id":42,"login":"octocat","name":"Display Name"}"""));
        });
        script.Add(async (request, _) =>
        {
            Assert.Equal("/credentials/revoke", request.RequestUri!.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            Assert.Contains(Token, await request.Content!.ReadAsStringAsync());
            return Fixture("revoke-token.json");
        });

        await using var owner = Factory(script);
        string admin;
        await using (var factory = Factory(script, owner.Directory))
        {
            admin = await factory.SignInAsync();
            using var client = factory.CreateClient();
            var start = await Call(client, HttpMethod.Post, Path + "/connect", admin);
            Assert.Equal(HttpStatusCode.OK, start.Status);
            var waiting = start.Body.GetProperty("integration").GetProperty("waiting");
            Assert.Equal("WDJB-MJHT", waiting.GetProperty("code").GetString());
            Assert.DoesNotContain(SecretCode, start.Body.GetRawText());
            Assert.False(start.Body.GetProperty("integration").TryGetProperty("account", out _));
            var repeated = await Call(client, HttpMethod.Post, Path + "/connect", admin);
            Assert.Equal(start.Body.GetRawText(), repeated.Body.GetRawText());
            var connected = await DriveAsync(client, factory, admin, "connected");
            Assert.Equal("octocat", connected.GetProperty("account").GetProperty("name").GetString());
            Assert.DoesNotContain(Token, connected.GetRawText());
            using var db = factory.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT credential FROM integrations WHERE id = 'github'";
            Assert.DoesNotContain(Token, Encoding.UTF8.GetString((byte[])command.ExecuteScalar()!));
            Assert.DoesNotContain(factory.Logs, log => log.Contains(Token) || log.Contains(SecretCode));
        }

        await using var restarted = Factory(script, owner.Directory);
        using var nextClient = restarted.CreateClient();
        Assert.Equal("connected", Status((await Call(nextClient, HttpMethod.Get, Path, admin)).Body));
        var conflict = await Call(nextClient, HttpMethod.Post, Path + "/connect", admin);
        Assert.Equal(HttpStatusCode.Conflict, conflict.Status);
        var disconnected = await Call(nextClient, HttpMethod.Post, Path + "/disconnect", admin);
        Assert.Equal("not_connected", Status(disconnected.Body));
        Assert.True(disconnected.Body.GetProperty("revoked").GetBoolean());
        Assert.Equal(5, script.Calls);
    }

    [Fact]
    public async Task CancelDuringInitialRequestPreventsAStaleCodeFromAppearing()
    {
        var script = new Script();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        script.Add(async (request, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return await CodeAsync(request);
        });
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        var start = Call(client, HttpMethod.Post, Path + "/connect", admin);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("not_connected", Status((await Call(client, HttpMethod.Post, Path + "/cancel", admin)).Body));
        Assert.Equal("not_connected", Status((await start).Body));
        release.SetResult();
        Assert.Equal("not_connected", Status((await Call(client, HttpMethod.Get, Path, admin)).Body));
    }

    [Fact]
    public async Task LateTokenAfterCancelIsRevokedAndNeverInstalled()
    {
        var script = new Script();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        script.Add((request, _) => CodeAsync(request));
        script.Add(async (request, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return await TokenAsync(request, "token-granted.json");
        });
        script.Add((request, _) =>
        {
            Assert.Equal("/credentials/revoke", request.RequestUri!.AbsolutePath);
            revoked.SetResult();
            return Task.FromResult(Fixture("revoke-token.json"));
        });
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        for (var tick = 0; tick < 20 && !entered.Task.IsCompleted; tick++)
        {
            factory.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("not_connected", Status((await Call(client, HttpMethod.Post, Path + "/cancel", admin)).Body));
        release.SetResult();
        await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("not_connected", Status((await Call(client, HttpMethod.Get, Path, admin)).Body));
    }

    [Fact]
    public async Task RevocationFailureStillDeletesTheLocalCredential()
    {
        var script = new Script();
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":42,"login":"octocat"}""")));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}")));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        await Call(client, HttpMethod.Post, Path + "/connect", admin);
        await DriveAsync(client, factory, admin, "connected");
        var result = await Call(client, HttpMethod.Post, Path + "/disconnect", admin);
        Assert.False(result.Body.GetProperty("revoked").GetBoolean());
        Assert.Equal("not_connected", Status(result.Body));
        Assert.Null(factory.Services.GetRequiredService<IntegrationCoordinator>().ReadCredential("github"));
        Assert.True((await Call(client, HttpMethod.Post, Path + "/disconnect", admin)).Body.GetProperty("revoked").GetBoolean());
    }

    [Fact]
    public async Task AnExpiredWaitEndsWithoutAnotherProviderCall()
    {
        var script = new Script();
        script.Add((request, _) => CodeAsync(request));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        factory.Time.Advance(TimeSpan.FromMinutes(15));
        var result = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("not_connected", Status(result.Body));
        Assert.Equal("expired", result.Body.GetProperty("integration").GetProperty("lastAttempt").GetString());
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task AFailedCodeRequestDoesNotPublishAnAttempt()
    {
        var script = new Script();
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.TooManyRequests, "{}")));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        var unavailable = await Call(client, HttpMethod.Post, Path + "/connect", admin);
        Assert.Equal(HttpStatusCode.BadGateway, unavailable.Status);
        Assert.Equal("integration_unavailable", unavailable.Body.GetProperty("code").GetString());
        var current = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("not_connected", Status(current.Body));
        Assert.False(current.Body.GetProperty("integration").TryGetProperty("lastAttempt", out _));
    }

    [Fact]
    public async Task SlowDownAndTransientErrorsKeepWaitingUntilTheOwnerDenies()
    {
        var script = new Script();
        await using var factory = Factory(script);
        var pollTimes = new ConcurrentQueue<DateTimeOffset>();
        script.Add((request, _) => CodeAsync(request));
        foreach (var (status, json) in new[]
        {
            (HttpStatusCode.OK, """{"error":"slow_down"}"""),
            (HttpStatusCode.ServiceUnavailable, "{}"),
            (HttpStatusCode.OK, """{"error":"access_denied"}"""),
        })
        {
            script.Add((request, _) =>
            {
                Assert.Equal("/login/oauth/access_token", request.RequestUri!.AbsolutePath);
                pollTimes.Enqueue(factory.Time.GetUtcNow());
                return Task.FromResult(Json(status, json));
            });
        }
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        var ended = await DriveAsync(client, factory, admin, "not_connected");
        Assert.Equal("denied", ended.GetProperty("lastAttempt").GetString());
        var polls = pollTimes.ToArray();
        Assert.Equal(3, polls.Length);
        Assert.True(polls[1] - polls[0] >= TimeSpan.FromSeconds(10));
        Assert.True(polls[2] - polls[1] >= TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AReplacementAccountClearsQueuedNotificationsAndRejectsStaleCredentialUpdates()
    {
        var script = new Script();
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":42,"login":"octocat"}""")));
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":43,"login":"another-account"}""")));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        await Call(client, HttpMethod.Post, Path + "/connect", admin);
        await DriveAsync(client, factory, admin, "connected");
        var coordinator = factory.Services.GetRequiredService<IntegrationCoordinator>();
        var old = coordinator.ReadCredential("github")!;
        Assert.True(coordinator.MarkCredentialRejected("github", old.Generation));
        var rejected = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("needs_attention", Status(rejected.Body));
        Assert.Equal("octocat", rejected.Body.GetProperty("integration").GetProperty("account").GetProperty("name").GetString());
        Assert.Null(coordinator.ReadCredential("github"));

        var device = factory.Pair(TestDevice.Create());
        var now = factory.Time.GetUtcNow();
        var queue = factory.Services.GetRequiredService<NotificationQueue>();
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", now.AddHours(1), [
            new(device, new Notification { Id = "old-account", Priority = NotificationPriority.Normal,
                Source = "GitHub", Title = "Old account", OccurredAt = now.ToUnixTimeSeconds() }),
        ]));
        await Call(client, HttpMethod.Post, Path + "/connect", admin);
        var replacement = await DriveAsync(client, factory, admin, "connected");
        Assert.Equal("another-account", replacement.GetProperty("account").GetProperty("name").GetString());
        Assert.True(coordinator.ReadCredential("github")!.ConnectedAt > old.ConnectedAt);
        Assert.False(coordinator.MarkCredentialRejected("github", old.Generation));
        Assert.Equal(0, queue.Purge("github"));
    }

    [Fact]
    public async Task FailedWaitsReportFailedAndRevokeATokenWhoseAccountCannotBeRead()
    {
        var script = new Script();
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        script.Add((request, _) => CodeAsync(request));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, """{"error":"device_flow_disabled"}""")));
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((request, _) =>
        {
            Assert.Equal("/user", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}"""));
        });
        script.Add(async (request, _) =>
        {
            Assert.Equal("/credentials/revoke", request.RequestUri!.AbsolutePath);
            Assert.Contains(Token, await request.Content!.ReadAsStringAsync());
            revoked.SetResult();
            return Fixture("revoke-token.json");
        });
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();

        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        var unknownError = await DriveAsync(client, factory, admin, "not_connected");
        Assert.Equal("failed", unknownError.GetProperty("lastAttempt").GetString());

        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        var unreadableAccount = await DriveAsync(client, factory, admin, "not_connected");
        Assert.Equal("failed", unreadableAccount.GetProperty("lastAttempt").GetString());
        await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(factory.Services.GetRequiredService<IntegrationCoordinator>().ReadCredential("github"));
        Assert.DoesNotContain(factory.Logs, log => log.Contains(Token) || log.Contains(SecretCode));
    }

    [Fact]
    public async Task ConnectWithoutACredentialKeyFailsBeforeCallingGitHub()
    {
        // The response code follows the Admin API Contract §6 decision on a missing key (#185).
        var script = new Script();
        await using var factory = Factory(script, credentialKey: false);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        var result = await Call(client, HttpMethod.Post, Path + "/connect", admin);
        Assert.Equal(HttpStatusCode.BadGateway, result.Status);
        Assert.Equal("integration_unavailable", result.Body.GetProperty("code").GetString());
        var current = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("not_connected", Status(current.Body));
        Assert.False(current.Body.GetProperty("integration").TryGetProperty("lastAttempt", out _));
        Assert.Equal(0, script.Calls);
    }

    [Fact]
    public async Task UnexpectedErrorsEndTheAttemptSoConnectCanBeRetried()
    {
        var script = new Script();
        script.Add((_, _) => throw new InvalidOperationException("unexpected before the code"));
        script.Add((request, _) => CodeAsync(request));
        script.Add((_, _) => throw new InvalidOperationException("unexpected while waiting"));
        script.Add((request, _) => CodeAsync(request));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();

        var beforeCode = await Call(client, HttpMethod.Post, Path + "/connect", admin);
        Assert.Equal(HttpStatusCode.BadGateway, beforeCode.Status);
        Assert.Equal("integration_unavailable", beforeCode.Body.GetProperty("code").GetString());
        var current = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("not_connected", Status(current.Body));
        Assert.False(current.Body.GetProperty("integration").TryGetProperty("lastAttempt", out _));

        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        var whileWaiting = await DriveAsync(client, factory, admin, "not_connected");
        Assert.Equal("failed", whileWaiting.GetProperty("lastAttempt").GetString());

        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        Assert.Equal(4, script.Calls);
    }

    [Fact]
    public async Task ADisconnectThatFailsLocallyStillEndsTheWaitAndKeepsTheCredential()
    {
        var script = new Script();
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":42,"login":"octocat"}""")));
        script.Add((request, _) => CodeAsync(request));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        await Call(client, HttpMethod.Post, Path + "/connect", admin);
        await DriveAsync(client, factory, admin, "connected");
        var coordinator = factory.Services.GetRequiredService<IntegrationCoordinator>();
        Assert.True(coordinator.MarkCredentialRejected("github", coordinator.ReadCredential("github")!.Generation));
        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));

        Execute(factory, "ALTER TABLE pending_notifications RENAME TO pending_notifications_unavailable");
        Assert.Equal(HttpStatusCode.InternalServerError, (await Call(client, HttpMethod.Post, Path + "/disconnect", admin)).Status);
        var kept = await Call(client, HttpMethod.Get, Path, admin);
        Assert.Equal("needs_attention", Status(kept.Body));
        Assert.Equal("octocat", kept.Body.GetProperty("integration").GetProperty("account").GetProperty("name").GetString());
        for (var tick = 0; tick < 6; tick++)
        {
            factory.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(4, script.Calls);

        Execute(factory, "ALTER TABLE pending_notifications_unavailable RENAME TO pending_notifications");
        var retried = await Call(client, HttpMethod.Post, Path + "/disconnect", admin);
        Assert.Equal("not_connected", Status(retried.Body));
        Assert.True(retried.Body.GetProperty("revoked").GetBoolean());
        Assert.Equal(4, script.Calls);
    }

    [Fact]
    public async Task UnexpectedRevocationErrorsReportNotRevokedAfterTheCredentialIsGone()
    {
        var script = new Script();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        script.Add((request, _) => CodeAsync(request));
        script.Add((request, _) => TokenAsync(request, "token-granted.json"));
        script.Add((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"id":42,"login":"octocat"}""")));
        script.Add((_, _) => throw new InvalidOperationException("unexpected during disconnect"));
        script.Add((request, _) => CodeAsync(request));
        script.Add(async (request, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return await TokenAsync(request, "token-granted.json");
        });
        script.Add((_, _) => throw new InvalidOperationException("unexpected during late-token cleanup"));
        script.Add((request, _) => CodeAsync(request));
        await using var factory = Factory(script);
        var admin = await factory.SignInAsync();
        using var client = factory.CreateClient();
        await Call(client, HttpMethod.Post, Path + "/connect", admin);
        await DriveAsync(client, factory, admin, "connected");

        var disconnected = await Call(client, HttpMethod.Post, Path + "/disconnect", admin);
        Assert.Equal(HttpStatusCode.OK, disconnected.Status);
        Assert.Equal("not_connected", Status(disconnected.Body));
        Assert.False(disconnected.Body.GetProperty("revoked").GetBoolean());
        Assert.Null(factory.Services.GetRequiredService<IntegrationCoordinator>().ReadCredential("github"));

        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        for (var tick = 0; tick < 20 && !entered.Task.IsCompleted; tick++)
        {
            factory.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("not_connected", Status((await Call(client, HttpMethod.Post, Path + "/cancel", admin)).Body));
        release.SetResult();
        // The second sanitized log means the late-token cleanup has handled its exception, not just reached GitHub.
        await WaitUntilAsync(() => factory.Logs.Count(log => log.Contains("credential revocation failed unexpectedly")) == 2);
        Assert.Equal("waiting", Status((await Call(client, HttpMethod.Post, Path + "/connect", admin)).Body));
        Assert.DoesNotContain(factory.Logs, log => log.Contains(Token) || log.Contains("unexpected during"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    private static void Execute(DeviceApiFactory factory, string sql)
    {
        using var connection = factory.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static DeviceApiFactory Factory(Script script, string? directory = null, bool credentialKey = true) => new(
        settings =>
        {
            if (credentialKey)
            {
                settings["Integrations:CredentialKey"] = Convert.ToBase64String(new byte[32]);
            }
        },
        directory,
        services =>
        {
            services.AddHttpClient(GitHubDeviceLogin.ClientName).ConfigurePrimaryHttpMessageHandler(() => script);
            var activity = services.Single(service => service.ImplementationType == typeof(GitHubActivityPoller));
            services.Remove(activity);
        });

    private static async Task<JsonElement> DriveAsync(HttpClient client, DeviceApiFactory factory, string session, string expected)
    {
        for (var tick = 0; tick < 40; tick++)
        {
            factory.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(20, TestContext.Current.CancellationToken);
            var response = await Call(client, HttpMethod.Get, Path, session);
            if (Status(response.Body) == expected)
            {
                return response.Body.GetProperty("integration");
            }
        }
        throw new InvalidOperationException($"Integration did not reach {expected}.");
    }

    private static string? Status(JsonElement body) => body.GetProperty("integration").GetProperty("status").GetString();

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Call(HttpClient client, HttpMethod method, string path,
        string? session, string origin = DeviceApiFactory.Origin)
    {
        using var request = DeviceApiFactory.Json(method, path, "", session, origin);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, json.RootElement.Clone());
    }

    private static async Task<HttpResponseMessage> CodeAsync(HttpRequestMessage request)
    {
        Assert.Contains("scope=repo+notifications", await request.Content!.ReadAsStringAsync());
        return Fixture("device-code.json", raw => raw.Replace("\"device_code\": \"REDACTED\"", $"\"device_code\": \"{SecretCode}\"")
            .Replace("\"user_code\": \"REDACTED\"", "\"user_code\": \"WDJB-MJHT\""));
    }

    private static async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, string fixture)
    {
        Assert.Contains($"device_code={SecretCode}", await request.Content!.ReadAsStringAsync());
        return Fixture(fixture, raw => raw.Replace("REDACTED", Token));
    }

    internal static HttpResponseMessage Fixture(string name, Func<string, string>? fill = null)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "GitHub", "Responses", name)));
        var record = json.RootElement;
        var body = record.TryGetProperty("body", out var value) ? value.GetRawText() : "{}";
        var response = Json((HttpStatusCode)record.GetProperty("status").GetInt32(), fill?.Invoke(body) ?? body);
        if (record.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                response.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
            }
        }
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Script : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        private int _calls;
        internal int Calls => _calls;

        internal void Add(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Assert.True(_responses.TryDequeue(out var response), $"Unexpected {request.Method} {request.RequestUri?.AbsolutePath}");
            return response(request, cancellationToken);
        }

        // The test shares the handler across hosts when proving restart recovery.
        protected override void Dispose(bool disposing) { }
    }
}
