using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mosaic.Server.Integrations;

internal sealed partial class GitHubActivityPoller(
    IntegrationCoordinator coordinator, GitHubActivityStore store, GitHubActivityClient client,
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
            catch (SqliteException exception)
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
        long? window = null;
        while (!cancellation.IsCancellationRequested)
        {
            while (state.NextPoll - time.GetUtcNow().ToUnixTimeSeconds() is > 0 and var seconds)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds, 3600)), time, cancellation);
            }
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var cutoff = Math.Max(credential.ConnectedAt, now - ThreeHours);
            var last = state.LastScan ?? credential.ConnectedAt;
            var since = window ?? Math.Max(credential.ConnectedAt - 1,
                Math.Max(now - ThreeHours - Overlap, last - last % Overlap - Overlap));
            var scan = new GitHubActivityScan(client, credential, cutoff, state.Interval);
            try
            {
                var result = await scan.RunAsync(since, pages, cancellation);
                var stamped = new GitHubPollState(now, Math.Max(now + scan.Interval, scan.RateLimitedUntil), scan.Interval);
                cancellation.ThrowIfCancellationRequested();
                if (!store.Save(credential.Generation, stamped, result.Activities))
                {
                    return;
                }
                state = stamped;
                // Hold a stable URL while the inbox is unchanged so every idle poll can use its validator.
                // Rebase an older window after a changed response to bound the next scan's catch-up.
                window = window.HasValue && scan.SawChangedPage && last - since > 2 * Overlap ? null : since;
                pages = result.Pages;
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
            catch (Exception exception) when (!cancellation.IsCancellationRequested
                && exception is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                state = Retry(state, now, ++failures, scan.Interval, scan.RateLimitedUntil);
                LogPollFailure(exception.GetType().Name);
            }

            cancellation.ThrowIfCancellationRequested();
            if (!store.Save(credential.Generation, state, []))
            {
                return;
            }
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
