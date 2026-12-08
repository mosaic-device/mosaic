
namespace Mosaic.Server.Integrations;

internal sealed partial class GitHubActivityPoller(
    IntegrationCoordinator coordinator, GitHubActivityStore store, GitHubActivityClient client, GitHubNotificationProducer producer,
    TimeProvider time, ILogger<GitHubActivityPoller> logger) : BackgroundService
{
    private const int ThreeHours = 3 * 60 * 60;
    private const int Overlap = 5 * 60;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (credential, changed) = coordinator.WatchGitHubCredential();
                if (credential is null)
                {
                    await changed.WaitAsync(stoppingToken);
                    continue;
                }

                using var connection = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var polling = PollAsync(credential, connection.Token);
                await Task.WhenAny(polling, changed);
                await connection.CancelAsync();
                await polling;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // The credential changed during a request or delay.
            }
            catch (Exception exception)
            {
                LogPollFailure(exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(60), time, stoppingToken);
            }
        }
    }

    private async Task PollAsync(IntegrationCredential credential, CancellationToken cancellation)
    {
        var state = store.Read();
        var pages = new Dictionary<string, GitHubInboxPage>(StringComparer.Ordinal);
        var failures = 0;
        var workflowPages = new Dictionary<string, GitHubWorkflowPage>(StringComparer.Ordinal);
        var knownActivity = store.ReadActivity().ToDictionary(activity => activity.Id, activity => activity.OccurredAt, StringComparer.Ordinal);
        long? window = null;
        await producer.DrainAsync(credential, cancellation);
        while (!cancellation.IsCancellationRequested)
        {
            while (state.NextPoll - time.GetUtcNow().ToUnixTimeSeconds() is > 0 and var seconds)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds, 3600)), time, cancellation);
            }
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var cutoff = Math.Max(credential.ConnectedAt, now - ThreeHours);
            var last = state.LastScan ?? credential.ConnectedAt;
            // Keep the full eligible event window searchable even if GitHub has not exposed its thread yet.
            var lowerBound = last - last % Overlap - ThreeHours - Overlap;
            var recentWindow = Math.Max(credential.ConnectedAt - 1, Math.Max(now - ThreeHours - 2 * Overlap, lowerBound));
            var since = window ?? recentWindow;
            var scan = new GitHubActivityScan(client, credential, cutoff, state.Interval, workflowPages, knownActivity);
            try
            {
                var result = await scan.RunAsync(since, now, pages, state.Threads, cancellation);
                var stamped = new GitHubPollState(now, Math.Max(now + scan.Interval, scan.RateLimitedUntil), scan.Interval)
                {
                    Threads = result.Threads,
                };
                cancellation.ThrowIfCancellationRequested();
                if (!store.Save(credential.Generation, stamped, result.Activities))
                {
                    return;
                }
                state = stamped;
                // Hold a stable URL while the inbox is unchanged so every idle poll can use its validator.
                // Rebase an older window after a changed response to bound the next scan's catch-up.
                window = scan.SawChangedPage && recentWindow - since > 2 * Overlap ? null : since;
                foreach (var activity in result.Activities)
                {
                    knownActivity.TryAdd(activity.Id, activity.OccurredAt);
                }
                foreach (var expired in knownActivity.Where(activity => activity.Value < cutoff).ToArray())
                {
                    knownActivity.Remove(expired.Key);
                }
                foreach (var expired in workflowPages.Where(page => page.Value.CheckedAt < cutoff).ToArray())
                {
                    workflowPages.Remove(expired.Key);
                }
                pages = result.Pages;
                await producer.DrainAsync(credential, cancellation, scan, result.Activities);
                if (scan.RateLimitedUntil > state.NextPoll)
                {
                    state = state with { NextPoll = scan.RateLimitedUntil };
                    if (!store.Save(credential.Generation, state, []))
                    {
                        return;
                    }
                }
                failures = 0;
                continue;
            }
            catch (GitHubActivityFailure failure) when (failure.Rejected)
            {
                coordinator.MarkCredentialRejected("github", credential.Generation);
                return;
            }
            catch (GitHubActivityFailure failure)
            {
                state = Retry(state, now, ++failures, failure.Interval ?? scan.Interval, failure.RetryAt);
                LogPollFailure(nameof(GitHubActivityFailure));
            }
            catch (Exception exception) when (!cancellation.IsCancellationRequested)
            {
                state = Retry(state, now, ++failures, scan.Interval, scan.RateLimitedUntil);
                LogPollFailure(exception.GetType().Name);
            }

            cancellation.ThrowIfCancellationRequested();
            if (!store.Save(credential.Generation, state, []))
            {
                return;
            }
            await producer.DrainAsync(credential, cancellation);
        }
    }

    private static GitHubPollState Retry(GitHubPollState state, long start, int failures, int interval, long retryAt)
    {
        var backoff = Math.Min(900, 60 * (1 << Math.Min(failures - 1, 4)));
        return state with { Interval = interval, NextPoll = Math.Max(start + Math.Max(interval, backoff), retryAt) };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub activity poll will retry after {FailureKind}.")]
    private partial void LogPollFailure(string failureKind);
}
