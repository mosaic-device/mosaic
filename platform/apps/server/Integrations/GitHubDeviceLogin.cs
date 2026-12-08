using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mosaic.Server.Integrations;

internal sealed record ConnectionOffer(string Secret, IntegrationWaiting Public, DateTimeOffset ExpiresAt, TimeSpan Interval)
{
    public override string ToString() => nameof(ConnectionOffer);
}
internal sealed record ProviderAccount(string Id, string Name);
internal enum PollKind { Waiting, SlowDown, Transient, Approved, Denied, Expired, Failed }
internal sealed record PollReply(PollKind Kind, string? Token = null, TimeSpan? RetryAfter = null)
{
    public override string ToString() => Kind.ToString();
}

internal interface IIntegrationProvider
{
    string Id { get; }
    string Name { get; }
    Task<ConnectionOffer?> BeginAsync(CancellationToken cancellationToken);
    Task<PollReply> PollAsync(ConnectionOffer offer, CancellationToken cancellationToken);
    Task<ProviderAccount?> IdentifyAsync(string credential, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(string credential, CancellationToken cancellationToken);
}

[JsonSerializable(typeof(Dictionary<string, string[]>))]
internal sealed partial class GitHubJson : JsonSerializerContext { }

internal sealed class GitHubDeviceLogin(IHttpClientFactory clients, IConfiguration configuration, TimeProvider time)
    : IIntegrationProvider
{
    internal const string ClientName = "github-device-login";
    private const string DefaultClientId = "Ov23liaLo1YOVwcpMwlM";
    private const string LoginUrl = "https://github.com/login/device";
    private readonly string _clientId = configuration["Integrations:GitHub:ClientId"] ?? DefaultClientId;
    public string Id => "github";
    public string Name => "GitHub";

    public async Task<ConnectionOffer?> BeginAsync(CancellationToken cancellationToken)
    {
        using var request = Form("https://github.com/login/device/code",
            ("client_id", _clientId), ("scope", "repo notifications"));
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        using var json = await ReadAsync(response, cancellationToken);
        var body = json.RootElement;
        var code = String(body, "user_code");
        var secret = String(body, "device_code");
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(secret) || String(body, "verification_uri") != LoginUrl
            || !Integer(body, "expires_in", out var expires) || expires is <= 0 or > 86400
            || !Integer(body, "interval", out var interval) || interval is <= 0 or > 86400)
        {
            return null;
        }
        var expiry = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds() + expires);
        var waiting = new IntegrationWaiting("code", code, LoginUrl,
            expiry.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        return new(secret, waiting, expiry, TimeSpan.FromSeconds(interval));
    }

    public async Task<PollReply> PollAsync(ConnectionOffer offer, CancellationToken cancellationToken)
    {
        using var request = Form("https://github.com/login/oauth/access_token", ("client_id", _clientId),
            ("device_code", offer.Secret), ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"));
        using var response = await SendAsync(request, cancellationToken);
        var retry = response.Headers.RetryAfter;
        TimeSpan? retryAfter = retry?.Delta ?? (retry?.Date is { } date ? date - time.GetUtcNow() : null);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
            || (response.StatusCode == HttpStatusCode.Forbidden && retryAfter is not null))
        {
            return new(PollKind.Transient, RetryAfter: retryAfter);
        }
        using var json = await ReadAsync(response, cancellationToken);
        var body = json.RootElement;
        if (response.IsSuccessStatusCode && String(body, "access_token") is { Length: > 0 } token)
        {
            return new(PollKind.Approved, token);
        }
        var kind = String(body, "error") switch
        {
            "authorization_pending" => PollKind.Waiting,
            "slow_down" => PollKind.SlowDown,
            "access_denied" => PollKind.Denied,
            "expired_token" => PollKind.Expired,
            _ => PollKind.Failed,
        };
        if (Integer(body, "interval", out var interval) && interval > 0)
        {
            var bodyInterval = TimeSpan.FromSeconds(interval);
            if (retryAfter is null || bodyInterval > retryAfter.Value)
            {
                retryAfter = bodyInterval;
            }
        }
        return new(kind, RetryAfter: retryAfter);
    }

    public async Task<ProviderAccount?> IdentifyAsync(string credential, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        using var json = await ReadAsync(response, cancellationToken);
        var body = json.RootElement;
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && number > 0
            && String(body, "login") is { Length: > 0 } login
            ? new(number.ToString(CultureInfo.InvariantCulture), login) : null;
    }

    public async Task<bool> RevokeAsync(string credential, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/credentials/revoke");
        request.Content = JsonContent.Create(new Dictionary<string, string[]> { ["credentials"] = [credential] },
            GitHubJson.Default.DictionaryStringStringArray);
        using var response = await SendAsync(request, cancellationToken);
        return response.StatusCode == HttpStatusCode.Accepted;
    }

    private static HttpRequestMessage Form(string url, params (string Key, string Value)[] fields) =>
        new(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields.Select(field => KeyValuePair.Create(field.Key, field.Value))),
        };

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.UserAgent.ParseAdd("Mosaic");
        request.Headers.Accept.ParseAdd(request.RequestUri!.Host == "api.github.com" ? "application/vnd.github+json" : "application/json");
        using var client = clients.CreateClient(ClientName);
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
    }

    private static string? String(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool Integer(JsonElement body, string key, out int number)
    {
        number = 0;
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }
}
