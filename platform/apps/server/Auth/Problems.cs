using System.Diagnostics;
using System.Globalization;

namespace Mosaic.Server.Auth;

/// <summary>The contract's error responses (Admin API Contract, section 3).</summary>
public static class Problems
{
    public const string ContentType = "application/problem+json";

    public static IResult ValidationFailed(HttpContext context, IReadOnlyDictionary<string, string[]>? errors, string title = "Some fields need attention.") =>
        Create(context, StatusCodes.Status400BadRequest, "validation_failed", title, errors);

    public static IResult InvalidCredentials(HttpContext context) =>
        Create(context, StatusCodes.Status401Unauthorized, "invalid_credentials", "Incorrect username or password.");

    /// <summary>No valid session on a protected endpoint, whatever the reason.</summary>
    public static IResult Unauthenticated(HttpContext context) =>
        Create(context, StatusCodes.Status401Unauthorized, "unauthenticated", "Log in to continue.");

    public static IResult InvalidSetupCode(HttpContext context) =>
        Create(context, StatusCodes.Status403Forbidden, "invalid_setup_code", "The setup code is incorrect.");

    public static IResult ForbiddenOrigin(HttpContext context) =>
        Create(context, StatusCodes.Status403Forbidden, "forbidden_origin", "This request did not come from the admin app.");

    public static IResult SetupAlreadyCompleted(HttpContext context) =>
        Create(context, StatusCodes.Status409Conflict, "setup_already_completed", "Setup has already been completed.");

    public static IResult SetupRequired(HttpContext context) =>
        Create(context, StatusCodes.Status409Conflict, "setup_required", "Create the admin account before logging in.");

    public static IResult DeviceNotFound(HttpContext context) =>
        Create(context, StatusCodes.Status404NotFound, "device_not_found", "That device isn't paired with this server.");

    public static IResult IntegrationNotFound(HttpContext context) =>
        Create(context, StatusCodes.Status404NotFound, "integration_not_found", "There's no integration with that ID.");

    public static IResult IntegrationConnected(HttpContext context, string name) =>
        Create(context, StatusCodes.Status409Conflict, "integration_connected",
            $"{name} is already connected; disconnect it first to connect another account.");

    public static IResult IntegrationUnavailable(HttpContext context, string name) =>
        Create(context, StatusCodes.Status502BadGateway, "integration_unavailable", $"Couldn't reach {name}; try again in a moment.");

    public static IResult InvalidPairingCode(HttpContext context) =>
        Create(context, StatusCodes.Status404NotFound, "invalid_pairing_code", "No device is showing that code; check it and try again.");

    public static IResult PairingCodeUsed(HttpContext context) =>
        Create(context, StatusCodes.Status409Conflict, "pairing_code_used", "That code was already used; enter the new code the device shows.");

    public static IResult PairingCodeExpired(HttpContext context) =>
        Create(context, StatusCodes.Status410Gone, "pairing_code_expired", "That code has expired; enter the one the device shows now.");

    /// <summary>429 with <c>Retry-After</c> in whole seconds.</summary>
    public static IResult TooManyRequests(HttpContext context, int retryAfterSeconds)
    {
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Create(context, StatusCodes.Status429TooManyRequests, "too_many_requests", "Too many attempts. Wait a moment and try again.");
    }

    /// <summary>Any unexpected failure. Never carries exception details; the trace ID links it to the server log.</summary>
    public static IResult InternalError(HttpContext context) =>
        Create(context, StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong.");

    private static IResult Create(HttpContext context, int status, string code, string title, IReadOnlyDictionary<string, string[]>? errors = null) =>
        Results.Json(
            new ApiProblem(status, code, title, Activity.Current?.Id ?? context.TraceIdentifier, errors),
            AuthJsonContext.Default.ApiProblem,
            ContentType,
            status);
}
