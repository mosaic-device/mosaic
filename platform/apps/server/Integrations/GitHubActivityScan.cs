using System.Globalization;
using System.Text.Json;
using static Mosaic.Server.Integrations.GitHubPayload;

namespace Mosaic.Server.Integrations;

internal sealed record GitHubInboxPage(string Etag, string? Next);
internal sealed record GitHubScanResult(IReadOnlyList<GitHubActivity> Activities, Dictionary<string, GitHubInboxPage> Pages,
    GitHubThread[] Threads);
internal sealed record GitHubWorkflowRun(long Id, long Attempt, string Name, string Branch, long UpdatedAt, bool FailedForOwner);
internal sealed record GitHubWorkflowPage(string Etag, string? Next, long? Total, GitHubWorkflowRun[] Runs, long CheckedAt);

internal sealed class GitHubActivityScan(GitHubActivityClient client, IntegrationCredential credential, long cutoff, int interval,
    Dictionary<string, GitHubWorkflowPage> workflowPages, IReadOnlyDictionary<string, long> knownActivity)
{
    internal int Interval { get; private set; } = interval;
    internal long RateLimitedUntil { get; private set; }
    internal bool SawChangedPage { get; private set; }

    internal async Task<GitHubScanResult> RunAsync(long since, long now, Dictionary<string, GitHubInboxPage> previous,
        GitHubThread[] previousThreads, CancellationToken cancellation)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(since).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var url = $"{GitHubActivityClient.Api}/notifications?all=true&since={Uri.EscapeDataString(start)}&per_page=50";
        var pages = new Dictionary<string, GitHubInboxPage>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var activities = new List<GitHubActivity>();
        var threads = previousThreads.Where(thread => thread.UpdatedAt >= cutoff)
            .ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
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
            foreach (var thread in page.Body.RootElement.EnumerateArray())
            {
                if (Text(thread, "id") is not { } id || !seen.Add(id))
                {
                    continue;
                }
                if (ReadThread(thread, id, now) is not { } current)
                {

                    continue;
                }
                if (!threads.TryGetValue(id, out var prior)
                    || prior != current with { NextAttempt = prior.NextAttempt, Attempts = prior.Attempts })
                {
                    threads[id] = current;
                }
            }
            if (page.Etag is { } etag)
            {
                pages.Add(url, new(etag, page.Next));
            }
            url = page.Next;
        }

        var workflowResults = new Dictionary<(string Repository, string Workflow, string Branch), long?>();
        foreach (var thread in threads.Values.Where(thread => thread.NextAttempt <= now).ToArray())
        {
            var path = RepositoryPath(thread.Repository)!;
            bool resolved;
            if (thread.PullNumber is { } number)
            {
                resolved = await FindReviewAsync(thread, path, number, activities, cancellation);
            }
            else
            {
                var key = (thread.Repository, Workflow: thread.Workflow!, Branch: thread.Branch!);
                if (!workflowResults.TryGetValue(key, out var latestCompletion))
                {
                    latestCompletion = await FindFailuresAsync(key.Repository, path, key.Workflow, key.Branch, now, activities, cancellation);
                    workflowResults.Add(key, latestCompletion);
                }
                resolved = latestCompletion >= thread.UpdatedAt - 5 * 60;
            }
            // A missing detail can be published after the inbox stops changing or after the server restarts.
            var delay = Math.Min(900, 60 * (1 << Math.Min(thread.Attempts, 4)));
            threads[thread.Id] = thread with
            {
                NextAttempt = resolved ? null : now + delay,
                Attempts = Math.Min(thread.Attempts + 1, 5),
            };
        }
        return new(activities, pages, threads.Values.ToArray());
    }

    private GitHubThread? ReadThread(JsonElement thread, string id, long now)
    {
        var subject = Field(thread, "subject");
        if (Timestamp(thread, "updated_at") is not { } updated || updated < cutoff
            || Text(Field(thread, "repository"), "full_name") is not { } name || RepositoryPath(name) is not { } path)
        {
            return null;
        }
        var reason = Text(thread, "reason") ?? "";
        if (Text(subject, "type") == "PullRequest" && PullNumber(subject, path) is { } number)
        {
            return new(id, updated, reason, name, number, null, null, now, 0);
        }
        return reason == "ci_activity" && FailedWorkflow(Text(subject, "title")) is { } workflow
            ? new(id, updated, reason, name, null, workflow.Name, workflow.Branch, now, 0) : null;
    }

    internal async Task<bool> ReviewStillRequestedAsync(string repository, int number, CancellationToken cancellation)
    {
        var path = RepositoryPath(repository);
        if (path is null)
        {
            return false;
        }
        using var pull = await GetAsync($"{path}/pulls/{number.ToString(CultureInfo.InvariantCulture)}", cancellation);
        return pull?.Body is { } body && OwnerReviewRequested(body.RootElement);
    }

    private static bool IsOpenPull(JsonElement pull) => Text(pull, "state") == "open"
        && Field(pull, "merged").ValueKind != JsonValueKind.True;

    private bool OwnerReviewRequested(JsonElement pull) => IsOpenPull(pull)
        && Field(pull, "requested_reviewers").EnumerateArray().Any(IsOwner);

    private async Task<bool> FindReviewAsync(GitHubThread thread, string path, int number, List<GitHubActivity> activities,
        CancellationToken cancellation)
    {
        var pullPath = $"{path}/pulls/{number.ToString(CultureInfo.InvariantCulture)}";
        using var pull = await GetAsync(pullPath, cancellation);
        if (pull?.Body is not { } body)
        {
            return true;
        }

        var root = body.RootElement;
        if (!OwnerReviewRequested(root))
        {
            return !IsOpenPull(root) || thread.Reason != "review_requested";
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
                    thread.Repository, title, number, author);
                latestId = eventId;
            }
        });
        if (complete && latest is not null && latest.OccurredAt >= cutoff)
        {
            activities.Add(latest);
        }
        // An active review can appear in the inbox before its timeline event is visible.
        return complete && latest is not null && latest.OccurredAt >= cutoff
            && (thread.Reason != "review_requested" || !knownActivity.ContainsKey(latest.Id)
                || latest.OccurredAt >= thread.UpdatedAt - 5 * 60);
    }

    private async Task<long?> FindFailuresAsync(string repository, string path, string workflow, string branch, long now,
        List<GitHubActivity> activities, CancellationToken cancellation)
    {
        // The notification does not identify the run. It tells us which workflow and branch to inspect.
        // Include all matching failed runs with independently verified completion times.
        var runs = new Dictionary<long, GitHubWorkflowRun>();
        var day = DateTimeOffset.FromUnixTimeSeconds(cutoff).UtcDateTime.Date;
        // A run can spend 35 days in each execution and be rerun for 30 days after its initial run.
        var oldest = new DateTimeOffset(day.AddDays(-100), TimeSpan.Zero).ToUnixTimeSeconds();
        var newest = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.Date.AddDays(1), TimeSpan.Zero)
            .ToUnixTimeSeconds() - 1;
        var search = $"{path}/actions/runs?branch={Uri.EscapeDataString(branch)}&per_page=100";
        if (!await FindWorkflowRunsAsync(search, oldest, newest, workflow, branch, now, runs, cancellation))
        {
            return null;
        }

        long? latestCompletion = null;
        var missingCompletion = false;
        foreach (var (id, run) in runs)
        {
            var runId = id.ToString(CultureInfo.InvariantCulture);
            for (var attempt = run.Attempt; attempt >= 1; attempt--)
            {
                var attemptId = attempt.ToString(CultureInfo.InvariantCulture);
                var attemptPath = $"{path}/actions/runs/{runId}/attempts/{attemptId}";
                var activityId = $"workflow:{runId}:{attemptId}";
                if (knownActivity.TryGetValue(activityId, out var known))
                {
                    latestCompletion = Math.Max(latestCompletion ?? known, known);
                    continue;
                }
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

                latestCompletion = Math.Max(latestCompletion ?? finished, finished);
                if (finished >= cutoff)
                {
                    activities.Add(new(activityId, "ci_failure", finished, repository, workflow, Branch: branch));
                }
            }
        }
        // GitHub can expose the inbox entry before Actions exposes its completed jobs.
        return missingCompletion ? null : latestCompletion;
    }

    private async Task<bool> FindWorkflowRunsAsync(string search, long start, long end, string workflow, string branch,
        long now, Dictionary<long, GitHubWorkflowRun> runs, CancellationToken cancellation)
    {
        var created = $"{FormatDate(start)}..{FormatDate(end)}";
        string? url = $"{search}&created={Uri.EscapeDataString(created)}";
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (url is not null)
        {
            RequireNewPage(visited, url);
            workflowPages.TryGetValue(url, out var cached);
            using var page = await GetAsync(url, cancellation, cached?.Etag);
            if (page is null)
            {
                return false;
            }

            GitHubWorkflowPage result;
            if (page.Body is { } body)
            {
                var root = body.RootElement;
                var entries = new List<GitHubWorkflowRun>();
                foreach (var run in Field(root, "workflow_runs").EnumerateArray())
                {
                    if (Number(run, "id") is > 0 and var id && Number(run, "run_attempt") is > 0 and var attempt
                        && Text(run, "name") is { } name && Text(run, "head_branch") is { } head
                        && Timestamp(run, "updated_at") is { } updated)
                    {
                        entries.Add(new(id, attempt, name, head, updated, FailedForOwner(run)));
                    }
                }
                result = new(page.Etag ?? "", page.Next, Number(root, "total_count"), entries.ToArray(), now);
                if (page.Etag is null)
                {
                    workflowPages.Remove(url);
                }
            }
            else
            {
                result = cached! with { Etag = page.Etag ?? cached.Etag, CheckedAt = now };
            }
            if (result.Etag.Length > 0)
            {
                workflowPages[url] = result;
            }
            // Filtered GitHub searches expose at most 1,000 runs. Partition dense ranges before paging.
            if (visited.Count == 1 && result.Total >= 1000 && start < end)
            {
                var middle = start + (end - start) / 2;
                return await FindWorkflowRunsAsync(search, middle + 1, end, workflow, branch, now, runs, cancellation)
                    && await FindWorkflowRunsAsync(search, start, middle, workflow, branch, now, runs, cancellation);
            }
            foreach (var run in result.Runs)
            {
                if (run.Name == workflow && run.Branch == branch && run.UpdatedAt >= cutoff)
                {
                    runs.TryAdd(run.Id, run);
                }
            }
            url = result.Next;
        }
        return true;
    }

    private static string FormatDate(long value) =>
        DateTimeOffset.FromUnixTimeSeconds(value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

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

    internal static string? RepositoryPath(string name)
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
