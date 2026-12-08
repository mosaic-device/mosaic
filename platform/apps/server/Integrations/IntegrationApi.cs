using System.Text.Json;
using System.Text.Json.Serialization;
using Mosaic.Server.Auth;

namespace Mosaic.Server.Integrations;

internal sealed record IntegrationAccount(string Name);
internal sealed record IntegrationWaiting(string Type, string Code, string Url, string ExpiresAt);
internal sealed record IntegrationView(
    string Id, string Name, string Status, IntegrationAccount? Account = null, IntegrationWaiting? Waiting = null, string? LastAttempt = null);
internal sealed record IntegrationList(IntegrationView[] Integrations);
internal sealed record IntegrationResponse(IntegrationView Integration);
internal sealed record IntegrationDisconnected(IntegrationView Integration, bool Revoked);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IntegrationList))]
[JsonSerializable(typeof(IntegrationResponse))]
[JsonSerializable(typeof(IntegrationDisconnected))]
internal sealed partial class IntegrationJson : JsonSerializerContext { }

internal static class IntegrationApi
{
    internal static void MapIntegrationApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/integrations").RequireAdminSession();
        group.MapGet("", (IntegrationCoordinator coordinator) =>
            Results.Json(new IntegrationList(coordinator.List()), IntegrationJson.Default.IntegrationList));
        group.MapGet("/{id}", (HttpContext context, string id, IntegrationCoordinator coordinator) =>
            coordinator.Find(id) is { } provider ? Snapshot(coordinator.Read(provider)) : Problems.IntegrationNotFound(context));
        group.MapPost("/{id}/connect", ConnectAsync);
        group.MapPost("/{id}/cancel", (HttpContext context, string id, IntegrationCoordinator coordinator) =>
            coordinator.Find(id) is { } provider ? Snapshot(coordinator.Cancel(provider)) : Problems.IntegrationNotFound(context));
        group.MapPost("/{id}/disconnect", DisconnectAsync);
    }

    private static async Task<IResult> ConnectAsync(HttpContext context, string id, IntegrationCoordinator coordinator)
    {
        if (coordinator.Find(id) is not { } provider)
        {
            return Problems.IntegrationNotFound(context);
        }
        var reply = await coordinator.ConnectAsync(provider).WaitAsync(context.RequestAborted);
        return reply.Kind switch
        {
            ConnectKind.Connected => Problems.IntegrationConnected(context, provider.Name),
            ConnectKind.Unavailable => Problems.IntegrationUnavailable(context, provider.Name),
            _ => Snapshot(reply.View!),
        };
    }

    private static async Task<IResult> DisconnectAsync(HttpContext context, string id, IntegrationCoordinator coordinator) =>
        coordinator.Find(id) is { } provider
            ? Results.Json(await coordinator.DisconnectAsync(provider), IntegrationJson.Default.IntegrationDisconnected)
            : Problems.IntegrationNotFound(context);

    private static IResult Snapshot(IntegrationView view) =>
        Results.Json(new IntegrationResponse(view), IntegrationJson.Default.IntegrationResponse);
}
