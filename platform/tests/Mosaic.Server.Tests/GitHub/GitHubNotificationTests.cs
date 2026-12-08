using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Mosaic.Device.V1;
using Mosaic.Server.Data;
using Mosaic.Server.Devices;
using Mosaic.Server.Integrations;
using Mosaic.Server.Tests.Devices;

namespace Mosaic.Server.Tests.GitHub;

public sealed class GitHubNotificationTests
{
    private static readonly string Key = Convert.ToBase64String(new byte[32]);
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 22, 52, 0, TimeSpan.Zero);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CapturedBotReviewWithChangedReasonFansOutAndSurvivesRestart()
    {
        var handler = new GitHubHandler(path => path switch
        {
            "/notifications" => Fixture("review-requests-5.json", FirstThread),
            "/repos/example-org/example-repo/pulls/1" => Fixture("pull-1.json"),
            "/repos/example-org/example-repo/issues/1/timeline" => Fixture("pull-1-timeline.json", raw =>
            {
                var timeline = JsonNode.Parse(raw)!.AsArray();
                var request = timeline.Single(entry => (string?)entry?["event"] == "review_requested")!;
                request["review_requester"]!["type"] = "Bot";
                request["review_requester"]!["login"] = "review-bot[bot]";
                var earlier = request.DeepClone();
                earlier["id"] = 9000069;
                earlier["created_at"] = "2026-12-02T21:46:10Z";
                timeline.Add(earlier);
                return timeline.ToJsonString();
            }),
            _ => throw new InvalidOperationException($"Unexpected request {path}"),
        });
        await using var owner = Factory(handler, Start);
        var online = TestDevice.Create();
        var offline = TestDevice.Create();
        var ids = Seed(owner, Start, [online, offline]);
        Notification first;
        await using (var server = Factory(handler, Start, owner.Directory))
        {
            await using var socket = await ConnectAsync(server, online);
            first = (await socket.ReceiveAsync()).Notification;
            Assert.Equal("GitHub", first.Source);
            Assert.Equal(NotificationPriority.Normal, first.Priority);
            Assert.Equal("Review requested: Test review request 1", first.Title);
            Assert.Equal("octo-author · example-org/example-repo#1", first.Text);
            Assert.Equal(new DateTimeOffset(2026, 12, 2, 21, 47, 10, TimeSpan.Zero).ToUnixTimeSeconds(), first.OccurredAt);
            var action = Assert.Single(first.Actions);
            Assert.Equal("approve", action.ActionId);
            Assert.Equal("Approve", action.Label);
            Assert.Equal("Approving…", action.RunningText);
            Assert.Equal("Approved ✓", action.SuccessText);
            Assert.True(action.RequiresConfirmation);
            await ConfirmAsync(socket, first.Id);
            await WaitAsync(() => Count(server, "pending_notifications", "payload IS NOT NULL") == 1);
            Assert.Equal(2, Count(server, "github_review_notification_targets"));
            var store = server.Services.GetRequiredService<GitHubActivityStore>();
            Assert.Empty(store.ReadUnhandled());
            Assert.Single(store.ReadActivity());

            server.Time.Advance(TimeSpan.FromMinutes(1));
            await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(1).ToUnixTimeSeconds());
            Assert.Equal(2, Count(server, "pending_notifications"));
        }

        await using var reopened = Factory(handler, Start.AddMinutes(2), owner.Directory);
        await using var second = await ConnectAsync(reopened, offline);
        Assert.Equal(first, (await second.ReceiveAsync()).Notification);
        await ConfirmAsync(second, first.Id);
        await WaitAsync(() => Count(reopened, "pending_notifications", "payload IS NOT NULL") == 0);
        Assert.Equal(2, Count(reopened, "pending_notifications"));
        using var connection = reopened.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT device_id, account_id, repository, pull_number, expires_at FROM github_review_notification_targets
            WHERE notification_id = $notification ORDER BY device_id
            """;
        query.Parameters.AddWithValue("$notification", first.Id);
        using var reader = query.ExecuteReader();
        foreach (var id in ids)
        {
            Assert.True(reader.Read());
            Assert.Equal(id, reader.GetInt64(0));
            Assert.Equal("1000006", reader.GetString(1));
            Assert.Equal("example-org/example-repo", reader.GetString(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(first.OccurredAt + 86400, reader.GetInt64(4));
        }
        Assert.False(reader.Read());
    }

    [Fact]
    public async Task CapturedFailedRunsHaveDistinctHighNotificationsAndNoActions()
    {
        var now = new DateTimeOffset(2026, 12, 3, 0, 28, 0, TimeSpan.Zero);
        var handler = new GitHubHandler(path => path switch
        {
            "/notifications" => Fixture("notifications-failed-run.json"),
            "/repos/example-org/example-repo/actions/runs" => Fixture("workflow-runs.json", raw =>
            {
                var root = JsonNode.Parse(raw)!;
                var runs = root["workflow_runs"]!.AsArray();
                runs[2]!["conclusion"] = "success";
                var queued = runs[2]!.DeepClone();
                queued["id"] = 9000001;
                queued["conclusion"] = null;
                queued["status"] = "queued";
                runs.Add(queued);
                return root.ToJsonString();
            }),
            "/repos/example-org/example-repo/actions/runs/1000024/attempts/1/jobs" => Json(
                """{"jobs":[{"completed_at":"2026-12-02T21:31:00Z"}]}"""),
            "/repos/example-org/example-repo/actions/runs/1000025/attempts/1/jobs" => Json(
                """{"jobs":[{"completed_at":"2026-12-02T21:33:00Z"},{"completed_at":"2026-12-02T21:34:00Z"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request {path}"),
        });
        await using var server = Factory(handler, now);
        var device = TestDevice.Create();
        Seed(server, now, [device]);
        await using var socket = await ConnectAsync(server, device);
        var first = (await socket.ReceiveAsync()).Notification;
        await ConfirmAsync(socket, first.Id);
        var second = (await socket.ReceiveAsync()).Notification;
        Assert.NotEqual(first.Id, second.Id);
        Assert.All(new[] { first, second }, notice =>
        {
            Assert.Equal("Build failed: Test build", notice.Title);
            Assert.Equal("example-org/example-repo · ci-failure", notice.Text);
            Assert.Equal(NotificationPriority.High, notice.Priority);
            Assert.Empty(notice.Actions);
        });
        Assert.Equal(now.AddHours(-2).AddMinutes(-57).ToUnixTimeSeconds(), first.OccurredAt);
        Assert.Equal(now.AddHours(-2).AddMinutes(-54).ToUnixTimeSeconds(), second.OccurredAt);
        await ConfirmAsync(socket, second.Id);
        await WaitAsync(() => Count(server, "pending_notifications", "payload IS NOT NULL") == 0);
        Assert.Equal(2, Count(server, "pending_notifications"));
        Assert.Equal(0, Count(server, "github_review_notification_targets"));
    }

    [Fact]
    public async Task DelayedWithdrawnReviewExpiredEventAndUnsupportedKindAreHandledWithoutDelivery()
    {
        var rechecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new GitHubHandler(path =>
        {
            if (path == "/notifications")
            {
                return Json("[]");
            }
            Assert.Equal("/repos/example-org/example-repo/pulls/1", path);
            rechecked.TrySetResult();
            return Fixture("pull-1.json", raw =>
            {
                var root = JsonNode.Parse(raw)!;
                root["requested_reviewers"] = new JsonArray();
                return root.ToJsonString();
            });
        });
        await using var server = Factory(handler, Start);
        var activity = Review(Start);
        Seed(server, Start, [TestDevice.Create()], [activity,
            new("workflow:1000025:1", "ci_failure", Start.AddHours(-3).ToUnixTimeSeconds(), "example-org/example-repo", "Test", Branch: "main"),
            new("mention:123", "mention", Start.ToUnixTimeSeconds(), "example-org/example-repo", "Ignored")]);
        using var client = server.CreateClient();
        await rechecked.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        var store = server.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.ReadUnhandled().Count == 0);
        Assert.Equal(3, store.ReadActivity().Count);
        Assert.Equal(0, Count(server, "pending_notifications"));
    }

    [Fact]
    public async Task FullDevicesRetryIndependentlyAndKeepTheirOriginalRecipientsAcrossRestart()
    {
        var handler = new GitHubHandler(_ => Json("[]"));
        await using var owner = Factory(handler, Start, poll: false);
        var review = Review(Start);
        var failure = new GitHubActivity("workflow:26:1", "ci_failure", Start.ToUnixTimeSeconds(),
            "example-org/example-repo", "Build", Branch: "main");
        GitHubActivity[] activities = [review, failure];
        var ids = Seed(owner, Start, [TestDevice.Create(), TestDevice.Create(), TestDevice.Create()], activities);
        await using (var server = Factory(handler, Start, owner.Directory, poll: false))
        {
            var services = server.Services;
            var queue = services.GetRequiredService<NotificationQueue>();
            var store = services.GetRequiredService<GitHubActivityStore>();
            var producer = services.GetRequiredService<GitHubNotificationProducer>();
            var credential = services.GetRequiredService<IntegrationCoordinator>().ReadCredential("github")!;
            var fill = ids.Skip(1).SelectMany(device => Enumerable.Range(0, PendingNotifications.MaxPendingPerDevice)
                .Select(index => new NotificationTarget(device, new Notification
                {
                    Id = $"existing-{index}",
                    Title = "Existing",
                    Source = "Other",
                    Priority = NotificationPriority.Normal,
                    OccurredAt = Start.ToUnixTimeSeconds(),
                }))).ToArray();
            Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("other", Start.AddMinutes(5), fill));

            await producer.DrainAsync(credential, Cancel, fresh: activities);
            Assert.Equal(activities, store.ReadUnhandled());
            Assert.Equal(2, Count(server, "pending_notifications", $"integration_key = 'github' AND device_id = {ids[0]}"));
            Assert.Equal(2, Count(server, "pending_notifications", "integration_key = 'github'"));
            Assert.Equal(4, Count(server, "github_notification_recipients"));
            Assert.Equal(1, Count(server, "github_review_notification_targets"));
        }

        await using var reopened = Factory(handler, Start.AddMinutes(1), owner.Directory, poll: false);
        Assert.NotNull(reopened.Devices.Revoke(ids[2]));
        var newDevice = reopened.Pair(TestDevice.Create());
        var reopenedServices = reopened.Services;
        reopenedServices.GetRequiredService<NotificationQueue>().Purge("other");
        var current = reopenedServices.GetRequiredService<IntegrationCoordinator>().ReadCredential("github")!;
        await reopenedServices.GetRequiredService<GitHubNotificationProducer>().DrainAsync(current, Cancel, fresh: activities);
        Assert.Empty(reopenedServices.GetRequiredService<GitHubActivityStore>().ReadUnhandled());
        Assert.Equal(0, Count(reopened, "github_notification_recipients"));
        Assert.Equal(4, Count(reopened, "pending_notifications", "integration_key = 'github'"));
        Assert.Equal(2, Count(reopened, "pending_notifications", $"integration_key = 'github' AND device_id = {ids[1]}"));
        Assert.Equal(0, Count(reopened, "pending_notifications", $"integration_key = 'github' AND device_id = {newDevice}"));
        Assert.Equal(2, Count(reopened, "github_review_notification_targets"));

        reopened.Time.Advance(TimeSpan.FromHours(3));
        await WaitAsync(() => Count(reopened, "pending_notifications") == 0);
        Assert.Equal(2, Count(reopened, "github_review_notification_targets"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedOrMergedPullIsSuppressedDuringDiscoveryAndDelayedDelivery(bool delayed)
    {
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new GitHubHandler(path =>
        {
            if (path == "/notifications")
            {
                return delayed ? Json("[]") : Fixture("review-requests-5.json", FirstThread);
            }
            Assert.Equal("/repos/example-org/example-repo/pulls/1", path);
            fetched.TrySetResult();
            return Fixture("pull-1.json", raw =>
            {
                var pull = JsonNode.Parse(raw)!;
                pull["state"] = "closed";
                pull["merged"] = delayed;
                return pull.ToJsonString();
            });
        });
        await using var server = Factory(handler, Start);
        Seed(server, Start, [TestDevice.Create()], delayed ? [Review(Start)] : null);
        using var client = server.CreateClient();
        await fetched.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        var store = server.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds() && store.ReadUnhandled().Count == 0);
        Assert.Equal(delayed ? 1 : 0, store.ReadActivity().Count);
        Assert.Equal(0, Count(server, "pending_notifications"));
        Assert.Equal(0, Count(server, "github_review_notification_targets"));
    }

    [Fact]
    public async Task PollingUnsupportedReasonsAndATeamOnlyReviewProducesNothing()
    {
        var handler = new GitHubHandler(path => path switch
        {
            "/notifications" => Fixture("review-requests-5.json", raw =>
            {
                var threads = JsonNode.Parse(raw)!.AsArray();
                threads[0]!["reason"] = "review_requested";
                threads[1]!["reason"] = "mention";
                threads[1]!["subject"]!["type"] = "Issue";
                threads[2]!["reason"] = "subscribed";
                threads[2]!["subject"]!["type"] = "Issue";
                return threads.ToJsonString();
            }),
            "/repos/example-org/example-repo/pulls/1" => Fixture("pull-1.json", raw =>
            {
                var pull = JsonNode.Parse(raw)!;
                pull["requested_reviewers"] = new JsonArray();
                pull["requested_teams"] = JsonNode.Parse("""[{"slug":"maintainers"}]""");
                return pull.ToJsonString();
            }),
            _ => throw new InvalidOperationException($"Unexpected request {path}"),
        });
        await using var server = Factory(handler, Start);
        Seed(server, Start, [TestDevice.Create()]);
        using var client = server.CreateClient();
        var store = server.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds());
        Assert.Empty(store.ReadActivity());
        Assert.Equal(0, Count(server, "pending_notifications"));
    }

    [Fact]
    public async Task ReplacedCredentialCannotCommitAndDisconnectPurgesPayloadsAndTargets()
    {
        await using var server = Factory(new GitHubHandler(_ => new(HttpStatusCode.Accepted)), Start, poll: false);
        var activity = Review(Start);
        var deviceId = Assert.Single(Seed(server, Start, [TestDevice.Create()], [activity]));
        var services = server.Services;
        var coordinator = services.GetRequiredService<IntegrationCoordinator>();
        var producer = services.GetRequiredService<GitHubNotificationProducer>();
        var store = services.GetRequiredService<GitHubActivityStore>();
        var old = coordinator.ReadCredential("github")!;
        var integrationStore = services.GetRequiredService<IntegrationStore>();
        var saved = integrationStore.Read("github")!;
        Assert.Equal(deviceId, Assert.Single(store.PendingRecipients(old.Generation, activity.Id)));
        integrationStore.Save("github", saved with { Generation = "replacement-generation" });

        var queue = services.GetRequiredService<NotificationQueue>();
        var target = new NotificationTarget(deviceId, GitHubNotificationContent.Build(activity, old.AccountId)!);
        Assert.Equal(NotificationEnqueueResult.ProducerUnavailable,
            queue.Enqueue("github", Start.AddHours(1), [target], (connection, transaction) =>
                store.CompleteRecipient(connection, transaction, old, activity, target)));
        await producer.DrainAsync(old, Cancel, fresh: [activity]);
        Assert.Single(store.ReadUnhandled());
        Assert.Equal(0, Count(server, "pending_notifications"));
        Assert.Equal(0, Count(server, "github_review_notification_targets"));

        var current = coordinator.ReadCredential("github")!;
        await producer.DrainAsync(current, Cancel, fresh: [activity]);
        Assert.Equal(1, Count(server, "pending_notifications", "payload IS NOT NULL"));
        Assert.Equal(1, Count(server, "github_review_notification_targets"));
        var disconnected = await coordinator.DisconnectAsync(coordinator.Find("github")!);
        Assert.True(disconnected.Revoked);
        Assert.Equal(0, Count(server, "pending_notifications", "payload IS NOT NULL"));
        Assert.Equal(0, Count(server, "github_review_notification_targets"));
        Assert.Empty(store.ReadActivity());
    }

    [Fact]
    public void TextIsPlainAndLimitsKeepWholeUnicodeTextElements()
    {
        var shortTitle = Review(Start) with { Title = "**Fix** [docs](https://example.net/path_(test)) ![badge](https://example.net/image) <b>ready</b>\u0000" };
        var plain = GitHubNotificationContent.Build(shortTitle, "owner")!;
        Assert.Equal("Review requested: Fix docs ready", plain.Title);
        var stripped = GitHubNotificationContent.Build(shortTitle with { Title = "https://example.net" }, "owner");
        Assert.Equal("Review requested: PR #1", stripped!.Title);
        var literal = GitHubNotificationContent.Build(shortTitle with { Title = "Support a*b and c*d" }, "owner");
        Assert.Equal("Review requested: Support a*b and c*d", literal!.Title);
        var numbered = GitHubNotificationContent.Build(shortTitle with { Kind = "ci_failure", Title = "1. Lint", Branch = "main" }, "owner");
        Assert.Equal("Build failed: 1. Lint", numbered!.Title);

        const string cluster = "👩‍💻";
        var longTitle = shortTitle with
        {
            Title = string.Concat(Enumerable.Repeat(cluster, 80)),
            Repository = string.Join(" ", Enumerable.Repeat("界界界", 150)),
        };
        var truncated = GitHubNotificationContent.Build(longTitle, "owner")!;
        Assert.EndsWith("…", truncated.Title);
        Assert.EndsWith("界界界…", truncated.Text);
        var visible = truncated.Title["Review requested: ".Length..^1];
        Assert.NotEmpty(visible);
        Assert.Empty(visible.Replace(cluster, "", StringComparison.Ordinal));
        Assert.True(Encoding.UTF8.GetByteCount(truncated.Title) <= NotificationRules.MaxTitleBytes);
        Assert.True(new System.Globalization.StringInfo(truncated.Text).LengthInTextElements <= 280);
        Assert.Null(NotificationRules.Check(truncated));
        Assert.Equal(truncated.Id, GitHubNotificationContent.Build(longTitle, "owner")!.Id);
        Assert.NotEqual(truncated.Id, GitHubNotificationContent.Build(longTitle, "another-owner")!.Id);
    }

    private static GitHubActivity Review(DateTimeOffset now) => new("review:1000018", "review_requested",
        now.AddMinutes(-1).ToUnixTimeSeconds(), "example-org/example-repo", "Review me", 1, "octo-author");

    private static DeviceApiFactory Factory(GitHubHandler handler, DateTimeOffset now, string? directory = null, bool poll = true)
    {
        var factory = new DeviceApiFactory(config => config["Integrations:CredentialKey"] = Key, directory, services =>
        {
            services.AddHttpClient(GitHubActivityClient.Name).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(GitHubDeviceLogin.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            if (!poll)
            {
                services.Remove(services.Single(service => service.ImplementationType == typeof(GitHubActivityPoller)));
            }
        });
        factory.Time.SetUtcNow(now);
        return factory;
    }

    private static long[] Seed(DeviceApiFactory factory, DateTimeOffset now, TestDevice[] devices, GitHubActivity[]? saved = null)
    {
        var database = new MosaicDatabase(Path.Combine(factory.Directory, "mosaic.db"));
        database.Migrate();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Integrations:CredentialKey"] = Key,
        }).Build();
        var protection = new IntegrationCredentialProtection(configuration);
        const string generation = "test-generation";
        new IntegrationStore(database).Save("github", new("1000006", "octo-owner", protection.Encrypt("github", "test-token"),
            generation, now.AddHours(-4).ToUnixTimeSeconds(), false));
        if (saved is not null)
        {
            Assert.True(new GitHubActivityStore(database).Save(generation, new(null, 0, 60), saved));
        }
        var deviceStore = new DeviceStore(database, factory.Time);
        return devices.Select(device => deviceStore.Pair(device.SecretHash)!.Id).ToArray();
    }

    private static async Task<FakeDevice> ConnectAsync(DeviceApiFactory factory, TestDevice device)
    {
        var socket = await factory.ConnectAsync(device);
        Assert.NotNull((await socket.HandshakeAsync()).Paired);
        return socket;
    }

    private static Task ConfirmAsync(FakeDevice socket, string id) => socket.SendAsync(new DeviceToBackendEnvelope
    {
        NotificationReceipt = new() { NotificationId = id, Status = NotificationReceiptStatus.Stored },
    });

    private static long Count(DeviceApiFactory factory, string table, string condition = "1")
    {
        using var connection = factory.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {condition}";
        return (long)command.ExecuteScalar()!;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static string FirstThread(string raw) => $"[{JsonNode.Parse(raw)!.AsArray()[0]!.ToJsonString()}]";

    private static HttpResponseMessage Fixture(string file, Func<string, string>? replace = null) =>
        GitHubIntegrationTests.Fixture(file, replace);

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class GitHubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.AbsolutePath));

        protected override void Dispose(bool disposing)
        {
            // The same fixture handler can serve a restarted host.
        }
    }
}
