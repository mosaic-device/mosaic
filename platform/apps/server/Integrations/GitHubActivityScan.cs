using System.Globalization;
using System.Text.Json;
using static Mosaic.Server.Integrations.GitHubPayload;

namespace Mosaic.Server.Integrations;

internal sealed record GitHubInboxPage(string Etag, string? Next);
internal sealed record GitHubScanResult(IReadOnlyList<GitHubActivity> Activities, Dictionary<string, GitHubInboxPage> Pages);

internal sealed class GitHubActivityScan(GitHubActivityClient client, IntegrationCredential credential, long cutoff, int interval)
{
    private readonly HashSet<string> _threads = new(StringComparer.Ordinal);
    private readonly HashSet<(string Repository, string Workflow, string Branch)> _workflows = [];
    internal int Interval { get; private set; } = interval;
    internal long RateLimitedUntil { get; private set; }
    internal bool SawChangedPage { get; private set; }

    internal async Task<GitHubScanResult> RunAsync(long since, Dictionary<string, GitHubInboxPage> previous,
        CancellationToken cancellation)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(since).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var url = $"{GitHubActivityClient.Api}/notifications?all=true&since={Uri.EscapeDataString(start)}&per_page=50";
        var pages = new Dictionary<string, GitHubInboxPage>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var activities = new List<GitHubActivity>();
        while (url is not null)
        {
            RequireNewPage(visited, url);
            previous.TryGetValue(url, out var cached);
            using var page = (await GetAsync(url, cancellation, cached?.Etag, inbox: true))!;
            if (page.Body is null)
            {
                pages.Add(url, cached! with { Etag = page.Etag ?? cached.Etag });
                url = cached!.Next;
                continue;
            }

            SawChangedPage = true;
            var complete = true;
            foreach (var thread in page.Body.RootElement.EnumerateArray())
            {
                var id = Text(thread, "id");
                if (id is null || !_threads.Add(id))
                {
                    continue;
                }
                var repository = Field(thread, "repository");
                var subject = Field(thread, "subject");
                if (Text(repository, "full_name") is not { } name || RepositoryPath(name) is not { } path)
                {
                    continue;
                }
                if (Text(subject, "type") == "PullRequest" && PullNumber(subject, path) is { } number)
                {
                    complete &= await FindReviewAsync(name, path, number, activities, cancellation);
                }
                else if (Text(thread, "reason") == "ci_activity" && FailedWorkflow(Text(subject, "title")) is { } workflow
                    && _workflows.Add((name, workflow.Name, workflow.Branch)))
                {
                    complete &= await FindFailuresAsync(name, path, workflow.Name, workflow.Branch,
                        activities, cancellation);
                }
            }
            if (complete && page.Etag is { } etag)
            {
                pages.Add(url, new(etag, page.Next));
            }
            url = page.Next;
        }
        return new(activities, pages);
    }

    private async Task<bool> FindReviewAsync(string repository, string path, int number, List<GitHubActivity> activities,
        CancellationToken cancellation)
    {
        var pullPath = $"{path}/pulls/{number.ToString(CultureInfo.InvariantCulture)}";
        using var pull = await GetAsync(pullPath, cancellation);
        if (pull?.Body is not { } body)
        {
            return true;
        }

        var root = body.RootElement;
        if (!Field(root, "requested_reviewers").EnumerateArray().Any(IsOwner))
        {
            return true;
        }
        var title = Text(root, "title") ?? throw new InvalidDataException("GitHub omitted the pull request title.");
        var author = Text(Field(root, "user"), "login") ?? throw new InvalidDataException("GitHub omitted the pull request author.");
        var timelinePath = $"{path}/issues/{number.ToString(CultureInfo.InvariantCulture)}/timeline?per_page=100";
        GitHubActivity? latest = null;
        long latestId = 0;
        var complete = await ForEachAsync(timelinePath, null, cancellation, entry =>
        {
            if (Text(entry, "event") == "review_requested" && IsOwner(Field(entry, "requested_reviewer"))
                && Number(entry, "id") is > 0 and var eventId && Timestamp(entry, "created_at") is { } occurred
                && (latest is null || occurred > latest.OccurredAt || (occurred == latest.OccurredAt && eventId > latestId)))
            {
                latest = new($"review:{eventId.ToString(CultureInfo.InvariantCulture)}", "review_requested", occurred,
                    repository, title, number, author);
                latestId = eventId;
            }
        });
        if (complete && latest is not null && latest.OccurredAt >= cutoff)
        {
            activities.Add(latest);
        }
        // An active review can appear in the inbox before its timeline event is visible.
        return complete && latest is not null;
    }

    private async Task<bool> FindFailuresAsync(string repository, string path, string workflow, string branch,
        List<GitHubActivity> activities, CancellationToken cancellation)
    {
        // The notification does not identify the run. It tells us which workflow and branch to inspect.
        // Include all matching failed runs with independently verified completion times.
        var runs = new Dictionary<long, (long Attempt, bool FailedForOwner)>();
        var url = $"{path}/actions/runs?branch={Uri.EscapeDataString(branch)}&per_page=100";
        var complete = await ForEachAsync(url, "workflow_runs", cancellation, run =>
        {
            if (Text(run, "name") == workflow && Text(run, "head_branch") == branch
                && Number(run, "id") is > 0 and var id && Number(run, "run_attempt") is > 0 and var attempt
                && Timestamp(run, "updated_at") >= cutoff)
            {
                runs.TryAdd(id, (attempt, FailedForOwner(run)));
            }
        });
        if (!complete)
        {
            return false;
        }

        var resolved = false;
        var missingCompletion = false;
        foreach (var (id, run) in runs)
        {
            var runId = id.ToString(CultureInfo.InvariantCulture);
            for (var attempt = run.Attempt; attempt >= 1; attempt--)
            {
                var attemptId = attempt.ToString(CultureInfo.InvariantCulture);
                var attemptPath = $"{path}/actions/runs/{runId}/attempts/{attemptId}";
                if (attempt == run.Attempt)
                {
                    if (!run.FailedForOwner)
                    {
                        continue;
                    }
                }
                else
                {
                    // The list shows the latest attempt only. A later rerun can hide an earlier failure.
                    using var prior = await GetAsync(attemptPath, cancellation);
                    if (prior?.Body is not { } body || Timestamp(body.RootElement, "updated_at") < cutoff)
                    {
                        break;
                    }
                    if (!FailedForOwner(body.RootElement))
                    {
                        continue;
                    }
                }

                long? completion = null;
                var jobsComplete = await ForEachAsync(attemptPath + "/jobs?per_page=100", "jobs", cancellation, job =>
                {
                    if (Timestamp(job, "completed_at") is { } finished && (completion is null || finished > completion))
                    {
                        completion = finished;
                    }
                });
                if (!jobsComplete || completion is not { } finished)
                {
                    missingCompletion = true;
                    continue;
                }

                resolved = true;
                if (finished >= cutoff)
                {
                    activities.Add(new($"workflow:{runId}:{attemptId}", "ci_failure", finished, repository, workflow, Branch: branch));
                }
            }
        }
        // GitHub can expose the inbox entry before Actions exposes its completed jobs.
        return resolved && !missingCompletion;
    }

    private async Task<bool> ForEachAsync(string? url, string? property, CancellationToken cancellation, Action<JsonElement> visit)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (url is not null)
        {
            RequireNewPage(visited, url);
            using var page = await GetAsync(url, cancellation);
            if (page?.Body is not { } body)
            {
                return false;
            }
            var items = property is null ? body.RootElement : Field(body.RootElement, property);
            foreach (var item in items.EnumerateArray())
            {
                visit(item);
            }
            url = page.Next;
        }
        return true;
    }

    private async Task<GitHubPage?> GetAsync(string url, CancellationToken cancellation, string? etag = null, bool inbox = false)
    {
        if (RateLimitedUntil > 0)
        {
            throw new GitHubActivityFailure(false, Interval, RateLimitedUntil);
        }
        var page = await client.GetAsync(url, credential.Token, cancellation, etag, inbox);
        if (page is not null)
        {
            if (inbox && page.Interval is { } interval)
            {
                Interval = interval;
            }
            RateLimitedUntil = page.RateLimitedUntil;
        }
        return page;
    }

    private bool FailedForOwner(JsonElement run) =>
        Text(run, "conclusion") == "failure"
        && IsOwner(Field(run, "triggering_actor") is { ValueKind: JsonValueKind.Object } actor ? actor : Field(run, "actor"));

    private bool IsOwner(JsonElement user) =>
        Number(user, "id")?.ToString(CultureInfo.InvariantCulture) == credential.AccountId;

    private static void RequireNewPage(HashSet<string> visited, string url)
    {
        if (!visited.Add(url))
        {
            throw new InvalidDataException("GitHub returned a pagination loop.");
        }
    }

    private static string? RepositoryPath(string name)
    {
        var parts = name.Split('/');
        return parts is [var owner, var repo] && owner.Length > 0 && repo.Length > 0 && repo is not ("." or "..")
            && owner is not ("." or "..")
            ? $"{GitHubActivityClient.Api}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}" : null;
    }

    private static int? PullNumber(JsonElement subject, string path)
    {
        var prefix = path + "/pulls/";
        var url = Text(subject, "url");
        return url is not null && url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(url.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : null;
    }

    private static (string Name, string Branch)? FailedWorkflow(string? title)
    {
        const string Separator = " workflow run failed for ";
        const string Suffix = " branch";
        var split = title?.LastIndexOf(Separator, StringComparison.Ordinal) ?? -1;
        if (split <= 0 || !title!.EndsWith(Suffix, StringComparison.Ordinal)
            || split + Separator.Length + Suffix.Length >= title.Length)
        {
            return null;
        }
        return (title[..split], title[(split + Separator.Length)..^Suffix.Length]);
    }
}
