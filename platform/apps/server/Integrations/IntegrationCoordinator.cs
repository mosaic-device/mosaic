using System.Text.Json;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Integrations;

internal enum ConnectKind { Snapshot, Connected, Unavailable }
internal sealed record ConnectReply(ConnectKind Kind, IntegrationView? View = null);
internal sealed record IntegrationCredential(string Token, string Generation, long ConnectedAt, string AccountId)
{
    public override string ToString() => nameof(IntegrationCredential);
}

/// <summary>Serializes local state transitions. Network calls never hold the state lock.</summary>
internal sealed partial class IntegrationCoordinator(
    IEnumerable<IIntegrationProvider> providers,
    IntegrationStore store,
    IntegrationCredentialProtection protection,
    NotificationQueue notifications,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<IntegrationCoordinator> logger) : IHostedService
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(10);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, State> _states = providers.ToDictionary(provider => provider.Id, provider => new State(provider),
        StringComparer.Ordinal);
    private readonly HashSet<Attempt> _running = [];
    private TaskCompletionSource _githubCredentialChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Task[] active;
        lock (_gate)
        {
            active = _running.Select(attempt => attempt.Completion).ToArray();
        }
        // Idle pollers stop on ApplicationStopping. Let current requests finish so tokens
        // received on the way down can still be revoked within the host's shutdown budget.
        await Task.WhenAll(active).WaitAsync(cancellationToken);
    }

    internal IIntegrationProvider? Find(string id) => _states.GetValueOrDefault(id)?.Provider;

    internal void ValidateStoredCredentials()
    {
        foreach (var id in _states.Keys)
        {
            if (store.Read(id) is { } stored && protection.Decrypt(id, stored.Credential) is null)
            {
                throw new InvalidOperationException("The configured integration credential key cannot read stored credentials.");
            }
        }
    }

    internal IntegrationView[] List()
    {
        lock (_gate)
        {
            return _states.Values.Select(ReadLocked).ToArray();
        }
    }

    internal IntegrationView Read(IIntegrationProvider provider)
    {
        lock (_gate)
        {
            return ReadLocked(_states[provider.Id]);
        }
    }

    internal Task<ConnectReply> ConnectAsync(IIntegrationProvider provider)
    {
        lock (_gate)
        {
            var state = _states[provider.Id];
            var current = ReadLocked(state);
            if (state.Attempt is { } active)
            {
                return active.Ready.Task;
            }
            if (current.Status == "connected")
            {
                return Task.FromResult(new ConnectReply(ConnectKind.Connected));
            }
            if (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return Task.FromResult(new ConnectReply(ConnectKind.Unavailable));
            }
            if (!protection.IsConfigured)
            {
                LogFailure(provider.Id, "credential key not configured");
                return Task.FromResult(new ConnectReply(ConnectKind.Unavailable));
            }

            state.LastAttempt = null;
            var attempt = new Attempt();
            state.Attempt = attempt;
            _running.Add(attempt);
            attempt.Completion = Task.Run(() => RunAsync(state, attempt));
            return attempt.Ready.Task;
        }
    }

    internal IntegrationView Cancel(IIntegrationProvider provider)
    {
        lock (_gate)
        {
            var state = _states[provider.Id];
            var view = ReadLocked(state);
            return state.Attempt is not null ? EndLocked(state, null) : view;
        }
    }

    internal async Task<IntegrationDisconnected> DisconnectAsync(IIntegrationProvider provider)
    {
        StoredIntegration? stored;
        IntegrationView result;
        lock (_gate)
        {
            var state = _states[provider.Id];
            // End the wait before touching the database, so a failure below still keeps a late token out.
            // If the database work fails, the stored credential is untouched and Disconnect can be retried.
            var attempt = Detach(state);
            try
            {
                stored = store.Read(provider.Id);
                notifications.Purge(provider.Id, (connection, transaction) => IntegrationStore.Delete(connection, transaction, provider.Id));
                SignalCredentialChange(provider.Id);
                state.LastAttempt = null;
                // Built from the committed delete, not reread: a failed read here would skip the revoke below,
                // and a retry would then find nothing to revoke.
                result = new(provider.Id, provider.Name, "not_connected");
            }
            catch
            {
                attempt?.Ready.TrySetResult(new(ConnectKind.Unavailable));
                throw;
            }
            attempt?.Ready.TrySetResult(new(ConnectKind.Snapshot, result));
        }

        var revoked = stored is null or { Rejected: true }
            || (protection.Decrypt(provider.Id, stored.Credential) is { } token && await RevokeAsync(provider, token));
        return new(result, revoked);
    }

    // Used by the activity poller. A delayed rejection cannot change a replacement credential.
    internal IntegrationCredential? ReadCredential(string id)
    {
        lock (_gate)
        {
            return store.Read(id) is { Rejected: false } stored && protection.Decrypt(id, stored.Credential) is { } token
                ? new(token, stored.Generation, stored.ConnectedAt, stored.AccountId)
                : null;
        }
    }

    internal (IntegrationCredential? Credential, Task Changed) WatchGitHubCredential()
    {
        lock (_gate)
        {
            return (ReadCredential("github"), _githubCredentialChanged.Task);
        }
    }

    private void SignalCredentialChange(string id)
    {
        if (id == "github")
        {
            var previous = _githubCredentialChanged;
            _githubCredentialChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }

    internal bool MarkCredentialRejected(string id, string generation)
    {
        lock (_gate)
        {
            if (!store.Reject(id, generation))
            {
                return false;
            }
            SignalCredentialChange(id);
            return true;
        }
    }

    private IntegrationView ReadLocked(State state)
    {
        if (state.Attempt?.Offer is { } offer)
        {
            if (time.GetUtcNow() >= offer.ExpiresAt)
            {
                return EndLocked(state, "expired");
            }
            return new(state.Provider.Id, state.Provider.Name, "waiting", Waiting: offer.Public);
        }
        return DurableView(state);
    }

    private IntegrationView DurableView(State state)
    {
        var id = state.Provider.Id;
        var name = state.Provider.Name;
        return store.Read(id) switch
        {
            { Rejected: true } stored => new(id, name, "needs_attention", new(stored.AccountName), LastAttempt: state.LastAttempt),
            { } stored => new(id, name, "connected", new(stored.AccountName)),
            null => new(id, name, "not_connected", LastAttempt: state.LastAttempt),
        };
    }

    private IntegrationView EndLocked(State state, string? reason)
    {
        var view = DurableView(state) with { LastAttempt = reason };
        state.LastAttempt = reason;
        Detach(state)?.Ready.TrySetResult(new(ConnectKind.Snapshot, view));
        return view;
    }

    /// <summary>Stops the current wait so its poller exits and no late token can be installed.</summary>
    private static Attempt? Detach(State state)
    {
        var attempt = state.Attempt;
        state.Attempt = null;
        attempt?.Ended.TrySetResult();
        return attempt;
    }

    private async Task RunAsync(State state, Attempt attempt)
    {
        var provider = state.Provider;
        string? orphan = null;
        try
        {
            var offer = await RequestAsync(provider.BeginAsync, fallback: null);
            lock (_gate)
            {
                if (!ReferenceEquals(state.Attempt, attempt))
                {
                    return;
                }
                if (lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    EndLocked(state, null);
                    return;
                }
                if (offer is null)
                {
                    LogFailure(provider.Id, "device code request");
                    attempt.Ready.TrySetResult(new(ConnectKind.Unavailable));
                    EndLocked(state, null);
                    return;
                }
                attempt.Offer = offer;
                attempt.Ready.TrySetResult(new(ConnectKind.Snapshot, ReadLocked(state)));
            }

            var interval = offer.Interval;
            var wait = interval;
            while (await WaitToPollAsync(state, attempt, offer, wait))
            {
                var reply = await RequestAsync(token => provider.PollAsync(offer, token), new PollReply(PollKind.Transient));
                if (reply.Kind == PollKind.Approved)
                {
                    orphan = reply.Token!;
                    if (IsCurrent(state, attempt, offer)
                        && await RequestAsync(token => provider.IdentifyAsync(orphan, token), fallback: null) is { } account)
                    {
                        lock (_gate)
                        {
                            if (IsCurrentLocked(state, attempt, offer))
                            {
                                var old = store.Read(provider.Id);
                                var changedAccount = old is not null && old.AccountId != account.Id;
                                var connectedAt = old is null || changedAccount ? time.GetUtcNow().ToUnixTimeSeconds() : old.ConnectedAt;
                                var next = new StoredIntegration(account.Id, account.Name, protection.Encrypt(provider.Id, orphan),
                                    Guid.NewGuid().ToString("N"), connectedAt, false);
                                if (changedAccount)
                                {
                                    notifications.Purge(provider.Id, (connection, transaction) =>
                                    {
                                        IntegrationStore.Delete(connection, transaction, provider.Id);
                                        IntegrationStore.Save(connection, transaction, provider.Id, next);
                                    });
                                }
                                else
                                {
                                    store.Save(provider.Id, next);
                                }
                                SignalCredentialChange(provider.Id);
                                orphan = null;
                                EndLocked(state, null);
                            }
                        }
                    }
                    else
                    {
                        Finish(state, attempt, offer, "failed");
                    }
                    return;
                }

                if (reply.Kind is PollKind.Denied or PollKind.Expired or PollKind.Failed)
                {
                    Finish(state, attempt, offer, reply.Kind switch
                    {
                        PollKind.Denied => "denied",
                        PollKind.Expired => "expired",
                        _ => "failed",
                    });
                    return;
                }

                if (reply.Kind == PollKind.SlowDown)
                {
                    interval += TimeSpan.FromSeconds(5);
                }
                wait = reply.RetryAfter is { } retry && retry > interval ? retry : interval;
            }
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Only the exception type is logged: messages from lower layers aren't checked for credentials.
            LogUnexpected(provider.Id, ex.GetType().Name);
            lock (_gate)
            {
                if (ReferenceEquals(state.Attempt, attempt))
                {
                    // Settled without reading the database, which may be what failed. A connect still waiting
                    // for its code gets 502, which never started a wait; a published wait ends as failed.
                    state.LastAttempt = attempt.Ready.Task.IsCompleted ? "failed" : null;
                    Detach(state);
                    attempt.Ready.TrySetResult(new(ConnectKind.Unavailable));
                }
            }
        }
        finally
        {
            try
            {
                if (orphan is not null)
                {
                    await RevokeAsync(provider, orphan);
                }
            }
            finally
            {
                lock (_gate)
                {
                    _running.Remove(attempt);
                }
            }
        }
    }

    private async Task<bool> WaitToPollAsync(State state, Attempt attempt, ConnectionOffer offer, TimeSpan wait)
    {
        var remaining = offer.ExpiresAt - time.GetUtcNow();
        if (remaining > TimeSpan.Zero)
        {
            try
            {
                await attempt.Ended.Task.WaitAsync(wait < remaining ? wait : remaining, time, lifetime.ApplicationStopping);
                return false;
            }
            catch (TimeoutException)
            {
                // The poll or expiry is due.
            }
        }
        return IsCurrent(state, attempt, offer);
    }

    private bool IsCurrent(State state, Attempt attempt, ConnectionOffer offer)
    {
        lock (_gate)
        {
            return IsCurrentLocked(state, attempt, offer);
        }
    }

    private bool IsCurrentLocked(State state, Attempt attempt, ConnectionOffer offer)
    {
        if (!ReferenceEquals(state.Attempt, attempt) || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return false;
        }
        if (time.GetUtcNow() >= offer.ExpiresAt)
        {
            EndLocked(state, "expired");
            return false;
        }
        return true;
    }

    private void Finish(State state, Attempt attempt, ConnectionOffer offer, string reason)
    {
        lock (_gate)
        {
            if (IsCurrentLocked(state, attempt, offer))
            {
                if (reason == "failed")
                {
                    LogFailure(state.Provider.Id, "device authorization or account lookup");
                }
                EndLocked(state, reason);
            }
        }
    }

    private async Task<bool> RevokeAsync(IIntegrationProvider provider, string token)
    {
        bool revoked;
        try
        {
            revoked = await RequestAsync(cancellation => provider.RevokeAsync(token, cancellation), false);
        }
        catch (Exception ex)
        {
            // Revocation is best effort and runs after the credential is already gone locally, so nothing may escape.
            LogUnexpectedRevocation(provider.Id, ex.GetType().Name);
            return false;
        }
        if (!revoked)
        {
            LogFailure(provider.Id, "credential revocation");
        }
        return revoked;
    }

    private async Task<T> RequestAsync<T>(Func<CancellationToken, Task<T>> request, T fallback)
    {
        using var deadline = new CancellationTokenSource(RequestBudget, time);
        try
        {
            return await request(deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return fallback;
        }
    }

    private sealed class State(IIntegrationProvider provider)
    {
        internal IIntegrationProvider Provider { get; } = provider;
        internal Attempt? Attempt { get; set; }
        internal string? LastAttempt { get; set; }
    }

    private sealed class Attempt
    {
        internal ConnectionOffer? Offer { get; set; }
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal TaskCompletionSource<ConnectReply> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Integration {IntegrationId} failed at {Stage}")]
    private partial void LogFailure(string integrationId, string stage);

    [LoggerMessage(Level = LogLevel.Error, Message = "Integration {IntegrationId} connect attempt failed unexpectedly with {ExceptionType}")]
    private partial void LogUnexpected(string integrationId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Integration {IntegrationId} credential revocation failed unexpectedly with {ExceptionType}")]
    private partial void LogUnexpectedRevocation(string integrationId, string exceptionType);
}
