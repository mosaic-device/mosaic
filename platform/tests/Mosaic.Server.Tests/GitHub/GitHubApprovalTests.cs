using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Mosaic.Device.V1;
using Mosaic.Server.Data;
using Mosaic.Server.Devices;
using Mosaic.Server.Integrations;
using Mosaic.Server.Tests.Devices;

namespace Mosaic.Server.Tests.GitHub;

public sealed class GitHubApprovalTests
{
    private const string Notification = "github-test-review";
    private const string Account = "1000006";
    private const string Repository = "example-org/example-repo";
    private const string Pull = "/repos/" + Repository + "/pulls/1";
    private static readonly string Key = Convert.ToBase64String(new byte[32]);
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 18, 0, 0, TimeSpan.Zero);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ApprovesOnceAndReplaysAfterRestartAndTargetExpiry()
    {
        var handler = Normal();
        await using var owner = Factory(handler);
        var device = TestDevice.Create();
        Seed(owner, device, Notification, Now.AddSeconds(30));
        var request = Request('a');
        await using (var factory = Factory(handler, owner.Directory))
        {
            await using var socket = await ConnectAsync(factory, device);
            var result = await Exchange(socket, request);
            Assert.Equal(NotificationActionOutcome.Succeeded, result.Outcome);
            Assert.Empty(result.Reason);
            Assert.Equal(1, handler.Posts);
        }

        await using var reopened = Factory(handler, owner.Directory);
        reopened.Time.Advance(TimeSpan.FromMinutes(1));
        await using var reconnected = await ConnectAsync(reopened, device);
        await Send(reconnected, new NotificationActionRequest(request) { ActionId = "other" });
        var replay = await Exchange(reconnected, request);
        Assert.Equal(NotificationActionOutcome.Succeeded, replay.Outcome);
        var fresh = await Exchange(reconnected, Request('d'));
        Assert.Equal("Action unavailable", fresh.Reason);
        Assert.Equal(1, handler.Posts);
        Assert.Equal(3, handler.Requests);
    }

    [Theory]
    [InlineData("approve-closed.json", "PR closed")]
    [InlineData("approve-merged.json", "PR already merged")]
    [InlineData("approve-withdrawn-simulated.json", "Review no longer requested")]
    public async Task CurrentPullStateReturnsItsFinalReason(string fixture, string reason)
    {
        var handler = Normal(pull: fixture);
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var result = await Exchange(socket, Request('b'));
        Assert.Equal(NotificationActionOutcome.FailedFinal, result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public async Task OwnerApprovalOnALaterPageSucceedsAfterTheRequestWasCleared()
    {
        var handler = new Script((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == Pull)
            {
                return Reply(Fixture("approve-withdrawn-simulated.json"));
            }
            if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
            {
                return Reply(ApprovedReviews());
            }
            var page = Fixture("approve-no-reviews.json");
            page.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com{Pull}/reviews?per_page=100&page=2>; rel=\"next\"");
            return Reply(page);
        });
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('c'))).Outcome);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public async Task RejectsForeignExpiredUnknownAndUnofferedActionsWithoutGitHubCalls()
    {
        var handler = Normal();
        await using var factory = Factory(handler);
        var other = TestDevice.Create();
        var device = TestDevice.Create();
        Seed(factory, other, Notification);
        Seed(factory, device, "expired", Now.AddSeconds(-1));
        Seed(factory, device, "own");
        Seed(factory, device, "bad-repository", repository: "invalid repository");
        await using var socket = await ConnectAsync(factory, device);
        // This malformed frame produces no correlated result and must leave the socket available.
        await Send(socket, new() { NotificationId = "own", ActionId = "approve", RequestId = "wrong length" });
        foreach (var request in new[] { Request('d'), Request('e', "expired"), Request('f', "missing"), Request('2', "bad-repository"), new NotificationActionRequest(Request('1', "own")) { ActionId = "rerun" } })
        {
            var result = await Exchange(socket, request);
            Assert.Equal(NotificationActionOutcome.FailedFinal, result.Outcome);
            Assert.Equal("Action unavailable", result.Reason);
        }
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task CompetingDeviceGetsBusyAndReconnectingDeviceCanJoinAnAcceptedWrite()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Script(async (request, cancellation) =>
        {
            if (request.Method != HttpMethod.Post)
            {
                return StandardRead(request);
            }
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellation);
            return Fixture("approve-post-simulated.json");
        });
        await using var factory = Factory(handler);
        var first = TestDevice.Create();
        var other = TestDevice.Create();
        Seed(factory, first, Notification);
        Seed(factory, other, "another-notification-for-same-pull");
        await using var socket = await ConnectAsync(factory, first);
        await using var competitor = await ConnectAsync(factory, other);
        var accepted = Request('2');
        await Send(socket, accepted);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            var busy = await Exchange(competitor, Request('2', "another-notification-for-same-pull"));
            Assert.Equal(NotificationActionOutcome.FailedRetryable, busy.Outcome);
            Assert.Equal("Action already in progress", busy.Reason);
            var sameSocket = await Exchange(socket, Request('0'));
            Assert.Equal(NotificationActionOutcome.FailedRetryable, sameSocket.Outcome);
            await using var replacement = await ConnectAsync(factory, first);
            await Send(replacement, accepted);
            release.TrySetResult();
            var result = await ReadResult(replacement, accepted);
            Assert.Equal(NotificationActionOutcome.Succeeded, result.Outcome);
            Assert.Equal(1, handler.Posts);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task RestartReconcilesAnUnfinishedSubmissionWithoutWritingAgain()
    {
        var handler = new Script((request, _) =>
            Reply(request.RequestUri!.AbsolutePath == Pull ? Fixture("approve-withdrawn-simulated.json") : ReconciledReviews()));
        await using var owner = Factory(handler);
        var device = TestDevice.Create();
        var id = Seed(owner, device, Notification);
        owner.Time.Advance(TimeSpan.FromSeconds(10));
        var request = Request('3');
        var journal = new GitHubReviewAttemptStore(new MosaicDatabase(Path.Combine(owner.Directory, "mosaic.db")), owner.Time);
        var target = journal.FindTarget(id, Notification)!;
        Assert.True(journal.Begin(id, request, target));
        Assert.NotNull(journal.StartSubmission(id, request, target, "generation", null, null));

        await using var restarted = Factory(handler, owner.Directory);
        restarted.Time.Advance(TimeSpan.FromMinutes(2));
        await using var socket = await ConnectAsync(restarted, device);
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, request)).Outcome);
        Assert.Equal(NotificationActionOutcome.Succeeded, journal.Read(id, request.RequestId)!.Outcome);
        Assert.Null(journal.FindUncertainSubmission(target));
        Assert.Equal(0, handler.Posts);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task PostTimeoutReconciliationAllowsBoundedClockSkew(int serverClockAheadSeconds, bool confirms)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Script(async (request, cancellation) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            }
            return entered.Task.IsCompleted && request.RequestUri!.AbsolutePath.EndsWith("/reviews", StringComparison.Ordinal)
                ? ReconciledReviews() : StandardRead(request);
        });
        await using var factory = Factory(handler);
        factory.Time.Advance(TimeSpan.FromSeconds(serverClockAheadSeconds));
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var request = Request('b');
        await Send(socket, request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        factory.Time.Advance(TimeSpan.FromSeconds(5));
        var result = await ReadResult(socket, request);
        Assert.Equal(confirms ? NotificationActionOutcome.Succeeded : NotificationActionOutcome.FailedRetryable, result.Outcome);
        Assert.Equal(result, await Exchange(socket, request));
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task AmbiguousPostKeepsItsFenceUntilTheOwnerApprovalCanBeVerified()
    {
        var approved = false;
        var requestDisappeared = false;
        var handler = new Script((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                throw new HttpRequestException("The response was lost after the write may have committed.");
            }
            if (approved && request.RequestUri!.AbsolutePath.EndsWith("/reviews", StringComparison.Ordinal))
            {
                return Reply(ReconciledReviews());
            }
            return Reply(requestDisappeared && request.RequestUri!.AbsolutePath == Pull
                ? Fixture("approve-withdrawn-simulated.json") : StandardRead(request));
        });
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var first = Request('4');
        var uncertain = await Exchange(socket, first);
        Assert.Equal(NotificationActionOutcome.FailedRetryable, uncertain.Outcome);
        Assert.Equal("Couldn't reach GitHub", uncertain.Reason);
        Assert.Equal(uncertain, await Exchange(socket, first));
        requestDisappeared = true;
        Assert.Equal(NotificationActionOutcome.FailedRetryable, (await Exchange(socket, Request('5'))).Outcome);
        Assert.Equal(1, handler.Posts);

        approved = true;
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('6'))).Outcome);
        Assert.Equal(1, handler.Posts);
        Assert.Equal(uncertain, await Exchange(socket, first));
    }

    [Fact]
    public async Task AnEarlierApprovalDoesNotSatisfyANewReviewRequest()
    {
        var handler = new Script((request, _) => Reply(request.Method == HttpMethod.Post
            ? Fixture("approve-post-simulated.json")
            : request.RequestUri!.AbsolutePath == Pull ? Fixture("approve-requested.json") : ApprovedReviews()));
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('4'))).Outcome);
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task FreshAttemptMayWriteAfterSettledNegativeReadButOriginalAttemptNeverDoes()
    {
        var writes = 0;
        var handler = new Script((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                if (Interlocked.Increment(ref writes) == 1)
                {
                    throw new HttpRequestException("The request outcome is uncertain.");
                }
                return Reply(Fixture("approve-post-simulated.json",
                    raw => raw.Replace("1000096", "1000098", StringComparison.Ordinal)));
            }
            // An approval with the exact ID seen before the POST never confirms its outcome.
            return Reply(request.RequestUri!.AbsolutePath == Pull ? Fixture("approve-requested.json") : ReconciledReviews());
        });
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var original = Request('1');
        var uncertain = await Exchange(socket, original);
        Assert.Equal(NotificationActionOutcome.FailedRetryable, uncertain.Outcome);
        Assert.Equal(NotificationActionOutcome.FailedRetryable, (await Exchange(socket, Request('2'))).Outcome);
        Assert.Equal(1, handler.Posts);

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(uncertain, await Exchange(socket, original));
        Assert.Equal(1, handler.Posts);
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('3'))).Outcome);
        Assert.Equal(2, handler.Posts);
        Assert.Equal(uncertain, await Exchange(socket, original));
    }

    [Fact]
    public async Task UnfinishedReplayAfterRestartCannotResubmitEvenAfterSettling()
    {
        var handler = Normal();
        await using var owner = Factory(handler);
        var device = TestDevice.Create();
        var id = Seed(owner, device, Notification);
        var original = Request('4');
        var journal = new GitHubReviewAttemptStore(new MosaicDatabase(Path.Combine(owner.Directory, "mosaic.db")), owner.Time);
        var target = journal.FindTarget(id, Notification)!;
        Assert.True(journal.Begin(id, original, target));
        Assert.NotNull(journal.StartSubmission(id, original, target, "generation", null, null));

        await using var reopened = Factory(handler, owner.Directory);
        reopened.Time.Advance(TimeSpan.FromMinutes(2));
        await using var socket = await ConnectAsync(reopened, device);
        Assert.Equal(NotificationActionOutcome.FailedRetryable, (await Exchange(socket, original)).Outcome);
        Assert.Equal(0, handler.Posts);
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('5'))).Outcome);
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task SqliteBusyBeforeSubmissionAllowsAFreshAttempt()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Script(async (request, cancellation) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return Fixture("approve-post-simulated.json");
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/reviews", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
            return StandardRead(request);
        });
        await using var factory = Factory(handler, busyTimeout: TimeSpan.FromSeconds(1));
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var request = Request('4');
        await Send(socket, request);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            using var connection = factory.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
            using var writer = connection.BeginTransaction(deferred: false);
            release.TrySetResult();
            var failed = await ReadResult(socket, request);
            Assert.Equal(NotificationActionOutcome.FailedRetryable, failed.Outcome);
            Assert.Equal("Couldn't reach GitHub", failed.Reason);
            Assert.Equal(0, handler.Posts);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal(NotificationActionOutcome.Succeeded, (await Exchange(socket, Request('5'))).Outcome);
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task DefinitePreflightOutageIsRetryableAndRejectedTokenNeedsAttention()
    {
        var reads = 0;
        var handler = new Script((_, _) => Reply(new(Interlocked.Increment(ref reads) == 1
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Unauthorized)));
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var first = await Exchange(socket, Request('7'));
        Assert.Equal(NotificationActionOutcome.FailedRetryable, first.Outcome);
        Assert.Equal("Couldn't reach GitHub", first.Reason);
        var rejected = await Exchange(socket, Request('8'));
        Assert.Equal(NotificationActionOutcome.FailedFinal, rejected.Outcome);
        Assert.Equal("GitHub access lost: reconnect in admin", rejected.Reason);
        Assert.Equal("needs_attention", Assert.Single(factory.Services.GetRequiredService<IntegrationCoordinator>().List()).Status);
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public async Task ChangedGenerationBetweenPreflightAndSubmissionPreventsTheWrite()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Script(async (request, cancellation) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/reviews", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
            return StandardRead(request);
        });
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var request = Request('a');
        await Send(socket, request);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            var store = factory.Services.GetRequiredService<IntegrationStore>();
            var saved = store.Read("github")!;
            store.Save("github", saved with { Generation = "reconnected" });
            release.TrySetResult();
            var result = await ReadResult(socket, request);
            Assert.Equal(NotificationActionOutcome.FailedFinal, result.Outcome);
            Assert.Equal("Action unavailable", result.Reason);
            Assert.Equal(0, handler.Posts);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ValidationRaceReturnsTheNewStateWithoutRepeatingTheWrite()
    {
        var posted = false;
        var handler = new Script((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = true;
                return Reply(new(HttpStatusCode.UnprocessableEntity));
            }
            return Reply(posted && request.RequestUri!.AbsolutePath == Pull
                ? Fixture("approve-merged.json") : StandardRead(request));
        });
        await using var factory = Factory(handler);
        var device = TestDevice.Create();
        Seed(factory, device, Notification);
        await using var socket = await ConnectAsync(factory, device);
        var result = await Exchange(socket, Request('9'));
        Assert.Equal(NotificationActionOutcome.FailedFinal, result.Outcome);
        Assert.Equal("PR already merged", result.Reason);
        Assert.Equal(1, handler.Posts);
    }

    private static NotificationActionRequest Request(char id, string notification = Notification) =>
        new() { NotificationId = notification, ActionId = "approve", RequestId = new string(id, 32) };

    private static Task Send(FakeDevice socket, NotificationActionRequest request) =>
        socket.SendAsync(new DeviceToBackendEnvelope { NotificationActionRequest = request });

    private static async Task<NotificationActionResult> Exchange(FakeDevice socket, NotificationActionRequest request)
    {
        await Send(socket, request);
        return await ReadResult(socket, request);
    }

    private static async Task<NotificationActionResult> ReadResult(FakeDevice socket, NotificationActionRequest request)
    {
        var result = (await socket.ReceiveAsync()).NotificationActionResult;
        Assert.NotNull(result);
        Assert.Equal((request.NotificationId, request.ActionId, request.RequestId), (result.NotificationId, result.ActionId, result.RequestId));
        Assert.Null(NotificationRules.Check(result));
        return result;
    }

    private static async Task<FakeDevice> ConnectAsync(DeviceApiFactory factory, TestDevice device)
    {
        var socket = await factory.ConnectAsync(device);
        Assert.NotNull((await socket.HandshakeAsync()).Paired);
        return socket;
    }

    private static DeviceApiFactory Factory(Script handler, string? directory = null, TimeSpan? busyTimeout = null)
    {
        var factory = new DeviceApiFactory(settings => settings["Integrations:CredentialKey"] = Key, directory, services =>
        {
            services.AddHttpClient(GitHubApprovalClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            if (busyTimeout is { } timeout)
            {
                services.AddSingleton(provider => new MosaicDatabase(
                    provider.GetRequiredService<IConfiguration>()[MosaicDatabase.PathKey]!, timeout));
            }
            services.Remove(services.Single(service => service.ImplementationType == typeof(GitHubActivityPoller)));
        });
        factory.Time.SetUtcNow(Now);
        return factory;
    }

    private static long Seed(DeviceApiFactory factory, TestDevice device, string id, DateTimeOffset? expires = null, string repository = Repository)
    {
        var database = new MosaicDatabase(Path.Combine(factory.Directory, "mosaic.db"));
        database.Migrate();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Integrations:CredentialKey"] = Key,
        }).Build();
        var protection = new IntegrationCredentialProtection(config);
        new IntegrationStore(database).Save("github", new(Account, "octo-owner", protection.Encrypt("github", "approval-token"),
            "generation", Now.AddHours(-1).ToUnixTimeSeconds(), false));
        var deviceId = new DeviceStore(database, factory.Time).Pair(device.SecretHash)!.Id;
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            INSERT INTO github_review_notification_targets
                (notification_id, device_id, integration_id, account_id, repository, pull_number, expires_at)
            VALUES ($notification, $device, 'github', $account, $repository, 1, $expires)
            """);
        command.Parameters.AddWithValue("$notification", id);
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$account", Account);
        command.Parameters.AddWithValue("$repository", repository);
        command.Parameters.AddWithValue("$expires", (expires ?? Now.AddHours(1)).ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        return deviceId;
    }

    private static Script Normal(string pull = "approve-requested.json") => new((request, _) => Reply(request.Method == HttpMethod.Post
        ? Fixture("approve-post-simulated.json") : StandardRead(request, pull)));

    private static HttpResponseMessage StandardRead(HttpRequestMessage request, string pull = "approve-requested.json") =>
        Fixture(request.RequestUri!.AbsolutePath == Pull ? pull : "approve-no-reviews.json");

    private static HttpResponseMessage ApprovedReviews() => Fixture("approve-existing-review.json");

    private static HttpResponseMessage ReconciledReviews() => Fixture("approve-post-simulated.json", raw => $"[{raw}]");

    private static HttpResponseMessage Fixture(string name, Func<string, string>? fill = null) => GitHubIntegrationTests.Fixture(name, fill);

    private static Task<HttpResponseMessage> Reply(HttpResponseMessage response) => Task.FromResult(response);

    private sealed class Script(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _posts;
        private int _requests;
        internal int Posts => Volatile.Read(ref _posts);
        internal int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Equal("approval-token", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _posts);
                Assert.Equal(Pull + "/reviews", request.RequestUri.AbsolutePath);
                Assert.Equal("""{"event":"APPROVE"}""", await request.Content!.ReadAsStringAsync(cancellationToken));
            }
            return await respond(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            // The same script can serve a restarted host.
        }
    }
}
