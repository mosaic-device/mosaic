using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Mosaic.Server.Integrations;

internal sealed class GitHubActivityClient(IHttpClientFactory clients, TimeProvider time)
{
    internal const string Name = "github-activity";
    internal const string Api = "https://api.github.com";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    internal async Task<GitHubPage?> GetAsync(string url, string token, CancellationToken cancellation,
        string? etag = null, bool inbox = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != "api.github.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("GitHub provided an unexpected API URL.");
        }
        using var client = clients.CreateClient(Name);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("Mosaic");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (etag is not null)
        {
            request.Headers.IfNoneMatch.ParseAdd(etag);
        }

        using var timeout = new CancellationTokenSource(RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        var interval = HeaderNumber(response, "X-Poll-Interval") is > 0 and <= int.MaxValue and var seconds
            ? (int?)seconds : null;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var retry = response.Headers.RetryAfter is { } retryAfter
            ? retryAfter.Date?.ToUnixTimeSeconds() ?? now + (long)Math.Ceiling(retryAfter.Delta?.TotalSeconds ?? 0)
            : 0;
        var exhausted = HeaderNumber(response, "X-RateLimit-Remaining") == 0;
        if (exhausted)
        {
            retry = Math.Max(retry, HeaderNumber(response, "X-RateLimit-Reset") ?? 0);
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new GitHubActivityFailure(true, interval, 0);
        }
        if (response.StatusCode == HttpStatusCode.Forbidden && !inbox && !exhausted && retry == 0)
        {
            // GitHub or an intermediary can deny a repository with a plain-text or HTML body.
            var message = await response.Content.ReadAsStringAsync(linked.Token);
            if (!message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                && !message.Contains("rate-limit", StringComparison.OrdinalIgnoreCase)
                && !message.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
                && !message.Contains("abuse", StringComparison.OrdinalIgnoreCase))
            {
                return null; // The owner's token can be missing access to an individual repository.
            }
        }
        if (!inbox && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }
        var notModified = response.StatusCode == HttpStatusCode.NotModified && etag is not null;
        if (!response.IsSuccessStatusCode && !notModified)
        {
            throw new GitHubActivityFailure(false, interval, retry);
        }

        var next = NextLink(response);
        var validator = response.Headers.ETag?.ToString();
        var document = notModified ? null : await ReadAsync(response, linked.Token);
        return new(document, validator, next, interval, exhausted ? Math.Max(retry, now + 60) : 0);
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
    }

    private static long? HeaderNumber(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : null;

    internal static string? NextLink(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Link", out var headers))
        {
            foreach (var part in headers.SelectMany(value => value.Split(',')))
            {
                var link = part.Trim();
                var end = link.IndexOf('>');
                if (end > 1 && link[0] == '<' && link[(end + 1)..].Contains("rel=\"next\"", StringComparison.Ordinal))
                {
                    return link[1..end];
                }
            }
        }
        return null;
    }
}

internal sealed record GitHubPage(JsonDocument? Body, string? Etag, string? Next, int? Interval, long RateLimitedUntil)
    : IDisposable
{
    public void Dispose() => Body?.Dispose();
}

internal sealed class GitHubActivityFailure(bool rejected, int? interval, long retryAt) : Exception
{
    internal bool Rejected { get; } = rejected;
    internal int? Interval { get; } = interval;
    internal long RetryAt { get; } = retryAt;
}

internal static class GitHubPayload
{
    internal static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) ? found : default;

    internal static string? Text(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    internal static long? Number(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) ? number : null;

    internal static long? Timestamp(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } field && field.TryGetDateTimeOffset(out var date)
            ? date.ToUnixTimeSeconds() : null;
}
