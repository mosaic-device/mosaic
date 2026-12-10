using Mosaic.Device.V1;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal sealed partial class GitHubReviewActions(GitHubReviewAttemptStore store, IntegrationCoordinator integrations,
    GitHubApprovalClient client, IHostApplicationLifetime lifetime, TimeProvider time, ILogger<GitHubReviewActions> logger) : IHostedService
{
    private const string GitHub = "github";
    private const string AccessLost = "GitHub access lost: reconnect in admin";
    private const string Unreachable = "Couldn't reach GitHub";
    private readonly Lock _gate = new();
    private readonly Dictionary<(long Device, string Request), Running> _running = [];

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_gate)
        {
            pending = _running.Values.Select(running => running.Result).ToArray();
        }
        await Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    internal Task<NotificationActionResult?> HandleAsync(long device, NotificationActionRequest request)
    {
        if (!NotificationRules.ValidActionRequest(request))
        {
            return Task.FromResult<NotificationActionResult?>(null);
        }
        try
        {
            lock (_gate)
            {
                return Admit(device, request);
            }
        }
        catch (Exception error)
        {
            LogUnexpected(error.GetType().Name);
            return Answer(request, NotificationActionOutcome.FailedRetryable, Unreachable);
        }
    }

    private Task<NotificationActionResult?> Admit(long device, NotificationActionRequest request)
    {
        var key = (device, request.RequestId);
        var previous = store.Read(device, request.RequestId);
        if (previous is not null && (previous.NotificationId != request.NotificationId || previous.ActionId != request.ActionId))
        {
            return Task.FromResult<NotificationActionResult?>(null);
        }
        if (request.ActionId != "approve" || store.FindTarget(device, request.NotificationId) is not { } target)
        {
            return Answer(request, NotificationActionOutcome.FailedFinal, "Action unavailable");
        }
        if (previous?.Outcome is { } outcome)
        {
            return Answer(request, outcome, previous.Reason);
        }
        if (_running.TryGetValue(key, out var running))
        {
            return running.Result;
        }
        if (lifetime.ApplicationStopping.IsCancellationRequested || _running.Values.Any(item =>
            item.Notification == request.NotificationId || SamePull(item.Target, target)))
        {
            return Task.FromResult<NotificationActionResult?>(Busy(request));
        }
        if (previous is null && !store.Begin(device, request, target))
        {
            return Answer(request, NotificationActionOutcome.FailedFinal, "Action unavailable");
        }
        var task = Task.Run(() => ExecuteAsync(device, request, target));
        _running.Add(key, new(request.NotificationId, target, task));
        return task;
    }

    private async Task<NotificationActionResult?> ExecuteAsync(long device, NotificationActionRequest request, ReviewTarget target)
    {
        var keepUncertain = true;
        NotificationActionResult result;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12), time);
            var credential = integrations.ReadCredential(GitHub);
            if (credential is null || credential.AccountId != target.AccountId)
            {
                result = Result(request, NotificationActionOutcome.FailedFinal, AccessLost);
            }
            else
            {
                (result, keepUncertain) = await ApproveAsync(device, request, target, credential, budget.Token);
            }
        }
        catch (Exception error)
        {
            LogUnexpected(error.GetType().Name);
            result = Result(request, NotificationActionOutcome.FailedFinal, Unreachable);
        }

        lock (_gate)
        {
            try
            {
                store.Finish(device, result, target, keepUncertain);
            }
            catch (Exception error)
            {
                // If GitHub accepted the write, the previously committed marker still protects a replay.
                LogUnexpected(error.GetType().Name);
            }
            finally
            {
                _running.Remove((device, request.RequestId));
            }
        }
        return result;
    }

    private async Task<(NotificationActionResult Result, bool KeepUncertain)> ApproveAsync(long device,
        NotificationActionRequest request, ReviewTarget target, IntegrationCredential credential, CancellationToken cancellation)
    {
        var recovering = store.HasUncertainSubmission(target);
        GitHubPullReviewState state;
        try
        {
            state = await client.ReadAsync(target, credential.Token, recovering, cancellation);
        }
        catch (Exception error)
        {
            return (ProviderProblem(request, credential, error, recovering), recovering);
        }

        if (Decision(request, state, recovering) is { } decided)
        {
            return (decided, recovering && decided.Outcome != NotificationActionOutcome.Succeeded);
        }
        if (recovering)
        {
            return (Result(request, NotificationActionOutcome.FailedFinal, Unreachable), true);
        }

        if (cancellation.IsCancellationRequested)
        {
            return (Result(request, NotificationActionOutcome.FailedRetryable, Unreachable), false);
        }
        if (!store.StartSubmission(device, request, target, credential.Generation))
        {
            return (Result(request, NotificationActionOutcome.FailedFinal, "Action unavailable"), false);
        }

        try
        {
            await client.ApproveAsync(target, credential.Token, cancellation);
            return (Result(request, NotificationActionOutcome.Succeeded), false);
        }
        catch (GitHubApprovalFailure error) when (error.Kind is ApprovalFailureKind.Rejected or ApprovalFailureKind.AccessLost or ApprovalFailureKind.Retryable)
        {
            return (ProviderProblem(request, credential, error, false), false);
        }
        catch (Exception error)
        {
            // A failed transport or malformed success response may still represent a committed review.
            var uncertain = error is not GitHubApprovalFailure { Kind: ApprovalFailureKind.Changed };
            try
            {
                var current = await client.ReadAsync(target, credential.Token, reconcile: true, cancellation);
                if (Decision(request, current, recovering: true) is { } resolved)
                {
                    return (resolved, uncertain && resolved.Outcome != NotificationActionOutcome.Succeeded);
                }
            }
            catch (Exception reconcileError)
            {
                return (ProviderProblem(request, credential, reconcileError, uncertain), uncertain);
            }
            return (Result(request, NotificationActionOutcome.FailedFinal, Unreachable), uncertain);
        }
    }

    private static NotificationActionResult? Decision(NotificationActionRequest request, GitHubPullReviewState state, bool recovering)
    {
        if (state.Approved && (recovering || state.Open && !state.Merged))
        {
            return Result(request, NotificationActionOutcome.Succeeded);
        }
        if (state.Merged || !state.Open)
        {
            return Result(request, NotificationActionOutcome.FailedFinal, state.Merged ? "PR already merged" : "PR closed");
        }
        return state.Requested ? null : Result(request, NotificationActionOutcome.FailedFinal, "Review no longer requested");
    }

    private NotificationActionResult ProviderProblem(NotificationActionRequest request, IntegrationCredential credential,
        Exception error, bool uncertain)
    {
        if (error is GitHubApprovalFailure provider)
        {
            if (provider.Kind == ApprovalFailureKind.Rejected)
            {
                integrations.MarkCredentialRejected(GitHub, credential.Generation);
            }
            if (provider.Kind is ApprovalFailureKind.Rejected or ApprovalFailureKind.AccessLost)
            {
                return Result(request, NotificationActionOutcome.FailedFinal, AccessLost);
            }
        }
        return Result(request, uncertain ? NotificationActionOutcome.FailedFinal : NotificationActionOutcome.FailedRetryable, Unreachable);
    }

    internal static NotificationActionResult Busy(NotificationActionRequest request) =>
        Result(request, NotificationActionOutcome.FailedRetryable, "Action already in progress");

    private static Task<NotificationActionResult?> Answer(NotificationActionRequest request, NotificationActionOutcome outcome, string reason) =>
        Task.FromResult<NotificationActionResult?>(Result(request, outcome, reason));

    private static NotificationActionResult Result(NotificationActionRequest request, NotificationActionOutcome outcome, string reason = "") =>
        new() { NotificationId = request.NotificationId, ActionId = request.ActionId, RequestId = request.RequestId, Outcome = outcome, Reason = reason };

    private static bool SamePull(ReviewTarget first, ReviewTarget second) =>
        first.AccountId == second.AccountId && first.PullNumber == second.PullNumber
        && string.Equals(first.Repository, second.Repository, StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub approval operation failed with {ErrorType}.")]
    private partial void LogUnexpected(string errorType);

    private sealed record Running(string Notification, ReviewTarget Target, Task<NotificationActionResult?> Result);
}
