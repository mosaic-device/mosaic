using Mosaic.Device.V1;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal sealed partial class GitHubReviewActions(GitHubReviewAttemptStore store, IntegrationCoordinator integrations,
    GitHubApprovalClient client, IHostApplicationLifetime lifetime, TimeProvider time, ILogger<GitHubReviewActions> logger) : IHostedService
{
    private const string GitHub = "github";
    private const string AccessLost = "GitHub access lost: reconnect in admin";
    private const string Unreachable = "Couldn't reach GitHub";
    private const string Unavailable = "Action unavailable";
    private const int SubmissionSettleSeconds = 60;
    private const int ReviewClockSkewSeconds = 30;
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
            return Admit(device, request);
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
        if (previous is not null && !Matches(previous.NotificationId, previous.ActionId, request))
        {
            return Task.FromResult<NotificationActionResult?>(null);
        }
        // The journal already checked device and account ownership. A cached reply cannot start work.
        if (previous?.Outcome is { } outcome)
        {
            return Answer(request, outcome, previous.Reason);
        }

        var target = request.ActionId == "approve" ? store.FindTarget(device, request.NotificationId) : null;
        TaskCompletionSource<NotificationActionResult?> completion;
        lock (_gate)
        {
            if (_running.TryGetValue(key, out var running) && (target is not null || previous is not null))
            {
                return Matches(running.Notification, running.Action, request)
                    ? running.Result : Task.FromResult<NotificationActionResult?>(null);
            }
            if (target is null || target.PullNumber <= 0 || GitHubActivityScan.RepositoryPath(target.Repository) is null
                || target.Repository.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            {
                return Answer(request, NotificationActionOutcome.FailedFinal, Unavailable);
            }
            if (lifetime.ApplicationStopping.IsCancellationRequested || _running.Values.Any(item =>
                item.Notification == request.NotificationId || SamePull(item.Target, target)))
            {
                return Task.FromResult<NotificationActionResult?>(Busy(request));
            }
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _running.Add(key, new(request.NotificationId, request.ActionId, target, completion.Task));
        }

        _ = CompleteAsync(device, request, target, completion);
        return completion.Task;
    }

    private async Task CompleteAsync(long device, NotificationActionRequest request, ReviewTarget target,
        TaskCompletionSource<NotificationActionResult?> completion)
    {
        NotificationActionResult? result;
        try
        {
            result = await ExecuteAsync(device, request, target);
        }
        catch (Exception error)
        {
            LogUnexpected(error.GetType().Name);
            result = Result(request, NotificationActionOutcome.FailedRetryable, Unreachable);
        }

        lock (_gate)
        {
            _running.Remove((device, request.RequestId));
        }
        completion.TrySetResult(result);
    }

    private async Task<NotificationActionResult?> ExecuteAsync(long device, NotificationActionRequest request, ReviewTarget target)
    {
        // Read again after the reservation, in case a previous worker completed during admission.
        var attempt = store.Read(device, request.RequestId);
        if (attempt is not null && !Matches(attempt.NotificationId, attempt.ActionId, request))
        {
            return null;
        }
        if (attempt?.Outcome is { } existing)
        {
            return Result(request, existing, attempt.Reason);
        }
        if (attempt is null && !store.Begin(device, request, target))
        {
            return Result(request, NotificationActionOutcome.FailedFinal, Unavailable);
        }

        Execution finished;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12), time);
            var credential = integrations.ReadCredential(GitHub);
            finished = credential is null || credential.AccountId != target.AccountId
                ? new(Result(request, NotificationActionOutcome.FailedFinal, AccessLost), KeepUncertain: attempt?.Submission is not null)
                : await ApproveAsync(device, request, target, credential, attempt?.Submission, budget.Token);
        }
        catch (Exception error)
        {
            LogUnexpected(error.GetType().Name);
            // Local admission failures must permit a fresh attempt. Preserve a marker from an earlier write.
            finished = new(Result(request, NotificationActionOutcome.FailedRetryable, Unreachable), KeepUncertain: true);
        }

        try
        {
            store.Finish(device, finished.Result, finished.KeepUncertain, finished.Confirmed);
        }
        catch (Exception error)
        {
            // A committed marker still prevents an unrecorded result from allowing a second POST.
            LogUnexpected(error.GetType().Name);
        }
        return finished.Result;
    }

    private async Task<Execution> ApproveAsync(long device, NotificationActionRequest request, ReviewTarget target,
        IntegrationCredential credential, ReviewSubmission? ownSubmission, CancellationToken cancellation)
    {
        var uncertain = ownSubmission ?? store.FindUncertainSubmission(target);
        GitHubPullReviewState state;
        try
        {
            state = await client.ReadAsync(target, credential.Token, reconcile: uncertain is not null, cancellation);
        }
        catch (Exception error)
        {
            return new(ProviderProblem(request, credential, error), KeepUncertain: uncertain is not null);
        }

        if (uncertain is not null && Confirms(state, uncertain))
        {
            return new(Result(request, NotificationActionOutcome.Succeeded), Confirmed: uncertain);
        }
        if (uncertain is not null && state.Open && !state.Merged
            && time.GetUtcNow().ToUnixTimeSeconds() - uncertain.StartedAt < SubmissionSettleSeconds)
        {
            // The requested reviewer can disappear before the new review is visible in history.
            return new(Result(request, NotificationActionOutcome.FailedRetryable, Unreachable), KeepUncertain: true);
        }
        if (Decision(request, state, allowExistingApproval: uncertain is null) is { } decided)
        {
            return new(decided, KeepUncertain: uncertain is not null);
        }
        if (ownSubmission is not null || cancellation.IsCancellationRequested)
        {
            return new(Result(request, NotificationActionOutcome.FailedRetryable, Unreachable), KeepUncertain: uncertain is not null);
        }

        var submission = store.StartSubmission(device, request, target, credential.Generation, state.Approval?.Id, uncertain);
        if (submission is null)
        {
            return new(Result(request, NotificationActionOutcome.FailedFinal, Unavailable));
        }

        try
        {
            await client.ApproveAsync(target, credential.Token, cancellation);
            return new(Result(request, NotificationActionOutcome.Succeeded));
        }
        catch (GitHubApprovalFailure error) when (error.Kind is ApprovalFailureKind.Rejected or ApprovalFailureKind.AccessLost or ApprovalFailureKind.Retryable)
        {
            return new(ProviderProblem(request, credential, error));
        }
        catch (Exception error)
        {
            var keep = error is not GitHubApprovalFailure { Kind: ApprovalFailureKind.Changed };
            try
            {
                var current = await client.ReadAsync(target, credential.Token, reconcile: true, cancellation);
                if (Confirms(current, submission))
                {
                    return new(Result(request, NotificationActionOutcome.Succeeded), Confirmed: submission);
                }
                if ((!keep || current.Merged || !current.Open)
                    && Decision(request, current, allowExistingApproval: false) is { } changed)
                {
                    return new(changed, KeepUncertain: keep);
                }
            }
            catch (Exception reconcileError)
            {
                return new(ProviderProblem(request, credential, reconcileError), KeepUncertain: keep);
            }
            return new(Result(request, NotificationActionOutcome.FailedRetryable, Unreachable), KeepUncertain: keep);
        }
    }

    private static bool Confirms(GitHubPullReviewState state, ReviewSubmission submission) =>
        state.Approval is { SubmittedAt: { } at } approval
        && approval.Id != submission.PriorApprovalId
        // GitHub timestamps the review using a different clock.
        && at >= submission.StartedAt - ReviewClockSkewSeconds;

    private static NotificationActionResult? Decision(NotificationActionRequest request, GitHubPullReviewState state,
        bool allowExistingApproval)
    {
        if (state.Merged || !state.Open)
        {
            return Result(request, NotificationActionOutcome.FailedFinal, state.Merged ? "PR already merged" : "PR closed");
        }
        if (state.Requested)
        {
            return null;
        }
        return allowExistingApproval && state.Approval is not null
            ? Result(request, NotificationActionOutcome.Succeeded)
            : Result(request, NotificationActionOutcome.FailedFinal, "Review no longer requested");
    }

    private NotificationActionResult ProviderProblem(NotificationActionRequest request, IntegrationCredential credential, Exception error)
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
        return Result(request, NotificationActionOutcome.FailedRetryable, Unreachable);
    }

    internal static NotificationActionResult Busy(NotificationActionRequest request) =>
        Result(request, NotificationActionOutcome.FailedRetryable, "Action already in progress");

    private static Task<NotificationActionResult?> Answer(NotificationActionRequest request, NotificationActionOutcome outcome, string reason) =>
        Task.FromResult<NotificationActionResult?>(Result(request, outcome, reason));

    private static NotificationActionResult Result(NotificationActionRequest request, NotificationActionOutcome outcome, string reason = "") =>
        new() { NotificationId = request.NotificationId, ActionId = request.ActionId, RequestId = request.RequestId, Outcome = outcome, Reason = reason };

    private static bool Matches(string notification, string action, NotificationActionRequest request) =>
        notification == request.NotificationId && action == request.ActionId;

    private static bool SamePull(ReviewTarget first, ReviewTarget second) =>
        first.AccountId == second.AccountId && first.PullNumber == second.PullNumber
        && string.Equals(first.Repository, second.Repository, StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub approval operation failed with {ErrorType}.")]
    private partial void LogUnexpected(string errorType);

    private sealed record Running(string Notification, string Action, ReviewTarget Target, Task<NotificationActionResult?> Result);
    private sealed record Execution(NotificationActionResult Result, bool KeepUncertain = false, ReviewSubmission? Confirmed = null);
}
