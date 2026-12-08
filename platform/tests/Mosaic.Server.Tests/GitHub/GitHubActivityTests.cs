using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Mosaic.Server.Data;
using Mosaic.Server.Integrations;
using Mosaic.Server.Tests.Devices;

namespace Mosaic.Server.Tests.GitHub;

public sealed class GitHubActivityTests
{
    private static readonly string Key = Convert.ToBase64String(new byte[32]);
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 22, 50, 0, TimeSpan.Zero);

    [Fact]
    public async Task FindsReadRequestsAndChangedReasonsWithoutReplayingEventsAfterRestart()
    {
        var inbox = "review-requests-2.json";
        var handler = new Script(request => request.RequestUri!.AbsolutePath switch
        {
            "/notifications" => Fixture(inbox, raw => raw.Replace("\"unread\": true", "\"unread\": false", StringComparison.Ordinal)),
            "/repos/example-org/example-repo/pulls/1" => Fixture("pull-1.json"),
            "/repos/example-org/example-repo/issues/1/timeline" => Fixture("pull-1-timeline.json"),
            "/repos/example-org/example-repo/pulls/3" => Fixture("pull-3.json"),
            "/repos/example-org/example-repo/issues/3/timeline" => Fixture("pull-3-timeline.json"),
            _ => Json("""{"requested_reviewers":[]}"""),
        });
        await using var owner = Factory(handler, Start);
        Seed(owner, Start.AddHours(-2));
        await using (var factory = Factory(handler, Start, owner.Directory))
        {
            using var server = factory.CreateClient();
            var store = factory.Services.GetRequiredService<GitHubActivityStore>();
            await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds());
            Assert.Equal("review:1000019", Assert.Single(store.ReadActivity()).Id);

            inbox = "review-requests-4.json";
            factory.Time.Advance(TimeSpan.FromMinutes(1));
            await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(1).ToUnixTimeSeconds());
            Assert.Equal(["review:1000018", "review:1000019"], store.ReadActivity().Select(item => item.Id));
        }

        inbox = "review-requests-5.json";
        await using var reopened = Factory(handler, Start.AddMinutes(2), owner.Directory);
        using var restarted = reopened.CreateClient();
        var reopenedStore = reopened.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => reopenedStore.Read().LastScan == Start.AddMinutes(2).ToUnixTimeSeconds());
        Assert.Equal(["review:1000018", "review:1000019"], reopenedStore.ReadActivity().Select(item => item.Id));
        Assert.All(handler.Requests.Where(url => url.AbsolutePath == "/notifications"),
            url => Assert.Contains("all=true", url.Query));
    }

    [Fact]
    public async Task ReusesTheExactQueryAndStopsOnRejectedCredential()
    {
        var step = 0;
        string? firstQuery = null;
        var handler = new Script(request =>
        {
            switch (Interlocked.Increment(ref step))
            {
                case 1:
                    firstQuery = request.RequestUri!.Query;
                    Assert.Empty(request.Headers.IfNoneMatch);
                    return Fixture("notifications-empty.json");
                case 2:
                    Assert.Equal(firstQuery, request.RequestUri!.Query);
                    Assert.NotEmpty(request.Headers.IfNoneMatch);
                    var unchanged = Fixture("notifications-unchanged.json");
                    unchanged.Headers.Remove("X-Poll-Interval");
                    unchanged.Headers.TryAddWithoutValidation("X-Poll-Interval", "120");
                    return unchanged;
                default:
                    return Fixture("notifications-token-rejected.json");
            }
        });
        await using var factory = Factory(handler, Start);
        Seed(factory, Start.AddHours(-1));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds());
        factory.Time.Advance(TimeSpan.FromMinutes(6));
        await WaitAsync(() => store.Read().Interval == 120);
        Assert.Equal(Start.AddMinutes(8).ToUnixTimeSeconds(), store.Read().NextPoll);
        factory.Time.Advance(TimeSpan.FromMinutes(2));
        var coordinator = factory.Services.GetRequiredService<IntegrationCoordinator>();
        await WaitAsync(() => coordinator.ReadCredential("github") is null);
        Assert.Equal("needs_attention", Assert.Single(coordinator.List()).Status);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Empty(store.ReadActivity());
    }

    [Fact]
    public async Task RetriesFromTheSameCheckpointAfterAPartialScanAndHonorsRateLimit()
    {
        var pages = 0;
        var handler = new Script(request =>
        {
            if (request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref pages) == 1)
                {
                    var limited = Json("{}", HttpStatusCode.Forbidden);
                    limited.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                    limited.Headers.TryAddWithoutValidation("X-RateLimit-Reset", Start.AddMinutes(4).ToUnixTimeSeconds().ToString());
                    return limited;
                }
                return Json("[]");
            }

            Assert.Empty(request.Headers.IfNoneMatch);
            var first = Json("[]");
            first.Headers.ETag = new("\"page-one\"");
            first.Headers.TryAddWithoutValidation("Link",
                "<https://api.github.com/notifications?all=true&page=2>; rel=\"next\"");
            return first;
        });
        await using var factory = Factory(handler, Start);
        Seed(factory, Start.AddHours(-1));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().NextPoll == Start.AddMinutes(4).ToUnixTimeSeconds());
        Assert.Null(store.Read().LastScan);
        Assert.Equal("connected", Assert.Single(factory.Services.GetRequiredService<IntegrationCoordinator>().List()).Status);
        factory.Time.Advance(TimeSpan.FromMinutes(4));
        await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(4).ToUnixTimeSeconds());
        Assert.Equal(2, pages);
    }

    [Fact]
    public async Task UsesWorkflowAttemptIdsAndJobCompletionTimesForFailedCi()
    {
        var now = new DateTimeOffset(2026, 12, 3, 0, 28, 0, TimeSpan.Zero);
        var handler = new Script(request => request.RequestUri!.AbsolutePath switch
        {
            "/notifications" => request.Headers.IfNoneMatch.Count > 0
                ? new(HttpStatusCode.NotModified) : Fixture("notifications-failed-run.json"),
            "/repos/example-org/example-repo/actions/runs" => WorkflowFixture(request),
            "/repos/example-org/example-repo/actions/runs/1000025/attempts/1" =>
                Json("""{"conclusion":"failure","updated_at":"2026-12-02T21:35:47Z","actor":{"id":1000006}}"""),
            "/repos/example-org/example-repo/actions/runs/1000025/attempts/1/jobs" =>
                Json("""{"jobs":[{"completed_at":"2026-12-02T21:28:00Z"},{"completed_at":"2026-12-02T21:34:00Z"}]}"""),
            "/repos/example-org/example-repo/actions/runs/1000024/attempts/1/jobs" =>
                Json("""{"jobs":[{"completed_at":"2026-12-02T21:31:00Z"}]}"""),
            "/repos/example-org/example-repo/actions/runs/1000023/attempts/1/jobs" =>
                Json("""{"jobs":[{"completed_at":"2026-12-02T21:27:00Z"}]}"""),
            _ => throw new InvalidOperationException("Unexpected GitHub endpoint."),
        });
        await using var factory = Factory(handler, now);
        Seed(factory, now.AddHours(-4));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == now.ToUnixTimeSeconds());
        var activities = store.ReadActivity();
        Assert.Equal(["workflow:1000024:1", "workflow:1000025:1"], activities.Select(item => item.Id));
        Assert.All(activities, item => Assert.Equal(("ci_failure", "Test build", "ci-failure"), (item.Kind, item.Title, item.Branch)));
        Assert.Equal(now.AddHours(-2).AddMinutes(-54).ToUnixTimeSeconds(), activities[1].OccurredAt);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => store.Read().LastScan == now.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Equal(activities, store.ReadActivity());
        Assert.Equal(2, handler.Requests.Count(url => url.AbsolutePath.EndsWith("/actions/runs", StringComparison.Ordinal)));
        Assert.Single(handler.Requests, url => url.AbsolutePath.EndsWith("/1000025/attempts/1/jobs", StringComparison.Ordinal));
    }

    private static HttpResponseMessage WorkflowFixture(HttpRequestMessage request)
    {
        Assert.Contains("created=", request.RequestUri!.Query);
        if (request.Headers.IfNoneMatch.Count > 0)
        {
            return new(HttpStatusCode.NotModified);
        }
        return Fixture("workflow-runs.json", raw =>
        {
            var document = JsonNode.Parse(raw)!;
            var rerun = document["workflow_runs"]![0]!;
            rerun["run_attempt"] = 2;
            rerun["conclusion"] = "success";
            return document.ToJsonString();
        });
    }

    [Fact]
    public async Task FirstConnectionFiltersTimelineEventsOlderThanTheConnection()
    {
        var handler = new Script(request => request.RequestUri!.AbsolutePath switch
        {
            "/notifications" => Fixture("review-requests-5.json"),
            "/repos/example-org/example-repo/pulls/1" => Fixture("pull-1.json"),
            "/repos/example-org/example-repo/issues/1/timeline" => Fixture("pull-1-timeline.json"),
            "/repos/example-org/example-repo/pulls/3" => Fixture("pull-3.json"),
            "/repos/example-org/example-repo/issues/3/timeline" => Fixture("pull-3-timeline.json"),
            _ => Json("""{"requested_reviewers":[]}"""),
        });
        await using var factory = Factory(handler, Start.AddMinutes(1));
        Seed(factory, Start.AddMinutes(-20));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Empty(store.ReadActivity());

        // The still-visible review now has a new request event. Its inbox timestamp can lag behind this scan.
        handler.Respond = request => request.RequestUri!.AbsolutePath == "/repos/example-org/example-repo/issues/1/timeline"
            ? Fixture("pull-1-timeline.json", raw => raw.Replace("2026-12-02T21:47:10Z", "2026-12-02T22:50:30Z", StringComparison.Ordinal))
            : request.RequestUri!.AbsolutePath == "/notifications" ? Fixture("review-requests-5.json")
            : Json("""{"state":"open","requested_reviewers":[{"id":1000006}],"title":"Review","user":{"login":"octo-author"}}""");
        // Other now-inaccessible timeline requests must stay on their real fixtures.
        var refreshed = handler.Respond;
        handler.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/issues/3/timeline", StringComparison.Ordinal)
            ? Fixture("pull-3-timeline.json")
            : request.RequestUri.AbsolutePath.EndsWith("/issues/2/timeline", StringComparison.Ordinal)
                ? Json("[]") : refreshed(request);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(2).ToUnixTimeSeconds());
        Assert.Equal("review:1000018", Assert.Single(store.ReadActivity()).Id);
    }

    [Fact]
    public async Task RetriesLateDetailsAcrossNotModifiedARebasedWindowAndRestart()
    {
        var requests = 0;
        string? originalQuery = null;
        var handler = new Script(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/pulls/1", StringComparison.Ordinal))
            {
                return Fixture("pull-1.json");
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/timeline", StringComparison.Ordinal))
            {
                return requests >= 5
                    ? Fixture("pull-1-timeline.json", raw => raw.Replace("2026-12-02T21:47:10Z", "2026-12-02T22:50:00Z", StringComparison.Ordinal))
                    : Json("[]");
            }

            switch (++requests)
            {
                case 1:
                    originalQuery = request.RequestUri.Query;
                    return Inbox("\"initial\"", (1, Start));
                case 2:
                    Assert.Equal(originalQuery, request.RequestUri.Query);
                    Assert.NotEmpty(request.Headers.IfNoneMatch);
                    return new(HttpStatusCode.NotModified);
                case 3:
                    return Inbox("\"empty\"");
                case 4:
                    Assert.NotEqual(originalQuery, request.RequestUri.Query);
                    return Inbox("\"new-window\"");
                default:
                    return Inbox("\"new-window\"");
            }
        });
        await using var owner = Factory(handler, Start);
        Seed(owner, Start.AddHours(-4));
        await using (var factory = Factory(handler, Start, owner.Directory))
        {
            using var server = factory.CreateClient();
            var store = factory.Services.GetRequiredService<GitHubActivityStore>();
            await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds());
            Assert.NotNull(Assert.Single(store.Read().Threads).NextAttempt);
            factory.Time.Advance(TimeSpan.FromMinutes(12));
            await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(12).ToUnixTimeSeconds());
            factory.Time.Advance(TimeSpan.FromMinutes(8));
            await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(20).ToUnixTimeSeconds());
            factory.Time.Advance(TimeSpan.FromMinutes(1));
            await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(21).ToUnixTimeSeconds());
            Assert.Empty(store.ReadActivity());
        }

        await using var reopened = Factory(handler, Start.AddMinutes(25), owner.Directory);
        using var restarted = reopened.CreateClient();
        var reopenedStore = reopened.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => reopenedStore.Read().LastScan == Start.AddMinutes(25).ToUnixTimeSeconds());
        Assert.Equal("review:1000018", Assert.Single(reopenedStore.ReadActivity()).Id);
        Assert.Null(Assert.Single(reopenedStore.Read().Threads).NextAttempt);
    }

    [Fact]
    public async Task ChangedPageSkipsUnchangedPullAndPlainTextDenialStaysLocal()
    {
        var inbox = 0;
        var handler = new Script(request => request.RequestUri!.AbsolutePath switch
        {
            "/notifications" => ++inbox == 1
                ? Inbox("\"first\"", (1, Start), (3, Start))
                : Inbox("\"changed\"", (1, Start.AddMinutes(1)), (3, Start)),
            "/repos/example-org/example-repo/pulls/1" => new(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("Repository access forbidden."),
            },
            "/repos/example-org/example-repo/pulls/3" => Fixture("pull-3.json"),
            "/repos/example-org/example-repo/issues/3/timeline" => Fixture("pull-3-timeline.json"),
            _ => throw new InvalidOperationException("Unexpected GitHub endpoint."),
        });
        await using var factory = Factory(handler, Start);
        Seed(factory, Start.AddHours(-2));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().LastScan == Start.ToUnixTimeSeconds());
        Assert.Equal("review:1000019", Assert.Single(store.ReadActivity()).Id);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Single(handler.Requests, url => url.AbsolutePath.EndsWith("/pulls/3", StringComparison.Ordinal));
        Assert.Single(handler.Requests, url => url.AbsolutePath.EndsWith("/issues/3/timeline", StringComparison.Ordinal));
        Assert.Equal(2, handler.Requests.Count(url => url.AbsolutePath.EndsWith("/pulls/1", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OutagesAndUnexpectedFailuresBackOffWithoutStoppingTheServer()
    {
        var calls = 0;
        var handler = new Script(_ =>
        {
            switch (++calls)
            {
                case 1:
                    return new(HttpStatusCode.ServiceUnavailable);
                case 2:
                    var unavailable = new HttpResponseMessage(HttpStatusCode.BadGateway);
                    unavailable.Headers.RetryAfter = new(TimeSpan.FromMinutes(4));
                    return unavailable;
                case 3:
                    throw new NotSupportedException("Unexpected HTTP handler failure.");
                default:
                    return Json("[]");
            }
        });
        await using var factory = Factory(handler, Start);
        Seed(factory, Start.AddHours(-1));
        using var server = factory.CreateClient();
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        await WaitAsync(() => store.Read().NextPoll == Start.AddMinutes(1).ToUnixTimeSeconds());
        Assert.Null(store.Read().LastScan);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => store.Read().NextPoll == Start.AddMinutes(5).ToUnixTimeSeconds());
        factory.Time.Advance(TimeSpan.FromMinutes(4));
        await WaitAsync(() => store.Read().NextPoll == Start.AddMinutes(9).ToUnixTimeSeconds());
        using var health = await server.GetAsync("/healthz", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        factory.Time.Advance(TimeSpan.FromMinutes(4));
        await WaitAsync(() => store.Read().LastScan == Start.AddMinutes(9).ToUnixTimeSeconds());
        Assert.Equal(4, calls);
    }

    private static HttpResponseMessage Inbox(string etag, params (int Number, DateTimeOffset Updated)[] threads)
    {
        var body = string.Join(",", threads.Select(thread => FormattableString.Invariant($$"""
            {"id":"{{thread.Number}}","updated_at":"{{thread.Updated:O}}","reason":"review_requested",
             "repository":{"full_name":"example-org/example-repo"},
             "subject":{"type":"PullRequest","url":"https://api.github.com/repos/example-org/example-repo/pulls/{{thread.Number}}"} }
            """)));
        var response = Json($"[{body}]");
        response.Headers.ETag = new(etag);
        return response;
    }

    [Fact]
    public async Task DoesNotCommitAResponseAfterDisconnect()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Script(_ => Json("[]"))
        {
            BeforeResponse = async () =>
            {
                arrived.TrySetResult();
                await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            },
        };
        await using var factory = Factory(handler, Start);
        Seed(factory, Start.AddHours(-1));
        using var server = factory.CreateClient();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var coordinator = factory.Services.GetRequiredService<IntegrationCoordinator>();
            _ = await coordinator.DisconnectAsync(coordinator.Find("github")!);
        }
        finally
        {
            release.TrySetResult();
        }
        var store = factory.Services.GetRequiredService<GitHubActivityStore>();
        Assert.Null(store.Read().LastScan);
        Assert.Empty(store.ReadActivity());
        Assert.False(store.Save("initial-generation", new(1, 2, 60), []));
    }

    private static DeviceApiFactory Factory(Script handler, DateTimeOffset now, string? directory = null)
    {
        var factory = new DeviceApiFactory(settings => settings["Integrations:CredentialKey"] = Key, directory, services =>
        {
            services.AddHttpClient(GitHubActivityClient.Name).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(GitHubDeviceLogin.ClientName).ConfigurePrimaryHttpMessageHandler(() => new RevokeHandler());
        });
        factory.Time.SetUtcNow(now);
        return factory;
    }

    private static void Seed(DeviceApiFactory factory, DateTimeOffset connected)
    {
        var database = new MosaicDatabase(Path.Combine(factory.Directory, "mosaic.db"));
        database.Migrate();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Integrations:CredentialKey"] = Key,
        }).Build();
        var protection = new IntegrationCredentialProtection(config);
        new IntegrationStore(database).Save("github", new("1000006", "octo-owner", protection.Encrypt("github", "test-token"),
            "initial-generation", connected.ToUnixTimeSeconds(), false));
    }

    private static HttpResponseMessage Fixture(string file, Func<string, string>? replace = null) =>
        GitHubIntegrationTests.Fixture(file, replace);

    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private static async Task WaitAsync(Func<bool> condition)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the hosted GitHub activity poller.");
            await Task.Delay(10, cancellation);
        }
    }

    private sealed class RevokeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
    }

    private sealed class Script(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal ConcurrentQueue<Uri> Requests { get; } = new();
        internal Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;
        internal Func<Task>? BeforeResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            Requests.Enqueue(request.RequestUri);
            if (BeforeResponse is not null)
            {
                await BeforeResponse();
            }
            return Respond(request);
        }

        protected override void Dispose(bool disposing)
        {
            // A second host can replay the same captured responses after a restart.
        }
    }
}
