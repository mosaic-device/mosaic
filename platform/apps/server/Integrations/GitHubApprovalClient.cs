using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static Mosaic.Server.Integrations.GitHubPayload;

namespace Mosaic.Server.Integrations;

internal sealed record GitHubReview(long Id, long? SubmittedAt);
internal sealed record GitHubPullReviewState(bool Merged, bool Open, bool Requested, GitHubReview? Approval);
internal enum ApprovalFailureKind { Retryable, Rejected, AccessLost, Changed, Ambiguous }
internal sealed class GitHubApprovalFailure(ApprovalFailureKind kind) : Exception
{
    internal ApprovalFailureKind Kind { get; } = kind;
}

internal sealed class GitHubApprovalClient(IHttpClientFactory clients, TimeProvider time)
{
    internal const string ClientName = "github-approval";

    internal async Task<GitHubPullReviewState> ReadAsync(ReviewTarget target, string token, bool reconcile, CancellationToken cancellation)
    {
        var path = PullPath(target);
        using var pull = await SendAsync(HttpMethod.Get, path, token, cancellation);
        var root = pull.Body.RootElement;
        var merged = Field(root, "merged").ValueKind == JsonValueKind.True;
        var open = Text(root, "state") switch
        {
            "open" => true,
            "closed" => false,
            _ => throw new InvalidDataException("GitHub omitted the pull request state."),
        };
        if (!reconcile && (merged || !open))
        {
            return new(merged, open, false, null);
        }

        string? url = path + "/reviews?per_page=100";
        var visited = new HashSet<string>(StringComparer.Ordinal);
        GitHubReview? approval = null;
        while (url is not null)
        {
            if (!visited.Add(url))
            {
                throw new InvalidDataException("GitHub returned a review pagination loop.");
            }
            using var page = await SendAsync(HttpMethod.Get, url, token, cancellation);
            foreach (var review in page.Body.RootElement.EnumerateArray())
            {
                if (MatchesAccount(Field(review, "user"), target.AccountId))
                {
                    approval = Text(review, "state") switch
                    {
                        "APPROVED" when Number(review, "id") is > 0 and var reviewId =>
                            new(reviewId, Timestamp(review, "submitted_at")),
                        "CHANGES_REQUESTED" or "DISMISSED" => null,
                        _ => approval,
                    };
                }
            }
            url = page.Next;
        }
        var requested = open && Field(root, "requested_reviewers").EnumerateArray()
            .Any(reviewer => MatchesAccount(reviewer, target.AccountId));
        return new(merged, open, requested, approval);
    }

    internal async Task ApproveAsync(ReviewTarget target, string token, CancellationToken cancellation)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, budget.Token);
        using var review = await SendAsync(HttpMethod.Post, PullPath(target) + "/reviews", token, linked.Token);
        var root = review.Body.RootElement;
        if (Text(root, "state") != "APPROVED" || !MatchesAccount(Field(root, "user"), target.AccountId)
            || Number(root, "id") is not > 0)
        {
            throw new GitHubApprovalFailure(ApprovalFailureKind.Ambiguous);
        }
    }

    private async Task<ReviewPage> SendAsync(HttpMethod method, string url, string token, CancellationToken cancellation)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != "api.github.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("GitHub provided an unexpected API URL.");
        }
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("Mosaic");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent("""{"event":"APPROVE"}""", Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode)
        {
            var kind = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => ApprovalFailureKind.Rejected,
                HttpStatusCode.TooManyRequests => ApprovalFailureKind.Retryable,
                HttpStatusCode.Forbidden when await IsRateLimitedAsync(response, cancellation) => ApprovalFailureKind.Retryable,
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone => ApprovalFailureKind.AccessLost,
                HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict => ApprovalFailureKind.Changed,
                _ => method == HttpMethod.Post ? ApprovalFailureKind.Ambiguous : ApprovalFailureKind.Retryable,
            };
            throw new GitHubApprovalFailure(kind);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
        return new(document, GitHubActivityClient.NextLink(response));
    }

    private static async Task<bool> IsRateLimitedAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Headers.RetryAfter is not null
            || (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
        {
            return true;
        }

        var message = await response.Content.ReadAsStringAsync(cancellation);
        return message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("abuse", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ReviewPage(JsonDocument Body, string? Next) : IDisposable
    {
        public void Dispose() => Body.Dispose();
    }

    private static bool MatchesAccount(JsonElement account, string expected) =>
        Number(account, "id")?.ToString(CultureInfo.InvariantCulture) == expected;

    private static string PullPath(ReviewTarget target)
    {
        var repository = GitHubActivityScan.RepositoryPath(target.Repository)
            ?? throw new InvalidDataException("The saved GitHub repository is invalid.");
        return $"{repository}/pulls/{target.PullNumber.ToString(CultureInfo.InvariantCulture)}";
    }
}
