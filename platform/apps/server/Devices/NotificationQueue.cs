using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;

namespace Mosaic.Server.Devices;

/// <summary>Persists integration notifications and drains each paired device in enqueue order.</summary>
public sealed partial class NotificationQueue(
    MosaicDatabase database, NotificationDelivery sender, TimeProvider time,
    IHostApplicationLifetime lifetime, ILogger<NotificationQueue> logger) : IHostedService
{
    internal static readonly TimeSpan ExpirySweepInterval = TimeSpan.FromMinutes(1);

    private readonly PendingNotifications _pending = new(database, time);
    private readonly CancellationTokenSource _shutdownDeadline = new();
    private readonly Lock _workersLock = new();
    private readonly Lock _dispatchLock = new();
    private readonly Dictionary<long, Worker> _workers = [];
    private readonly Dictionary<long, (string IntegrationKey, Delivery Delivery)> _attempts = [];
    private Task _expirySweep = Task.CompletedTask;

    Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        var timer = new PeriodicTimer(ExpirySweepInterval, time);
        _expirySweep = Task.Run(() => SweepExpiredAsync(timer));
        return Task.CompletedTask;
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        using var deadline = cancellationToken.Register(() => _shutdownDeadline.Cancel());
        Task[] active;
        lock (_workersLock)
        {
            active = [.. _workers.Values.Select(worker => worker.Completion), _expirySweep];
        }
        // ApplicationStopping stops idle workers and new dispatch. Started attempts can
        // still commit receipts until the host's shutdown budget runs out.
        await Task.WhenAll(active).WaitAsync(cancellationToken);
    }

    private async Task SweepExpiredAsync(PeriodicTimer timer)
    {
        var stopping = lifetime.ApplicationStopping;
        using (timer)
        {
            try
            {
                do
                {
                    stopping.ThrowIfCancellationRequested();
                    try
                    {
                        _pending.PruneExpired();
                    }
                    catch (SqliteException ex)
                    {
                        LogExpiryError(ex);
                    }
                }
                while (await timer.WaitForNextTickAsync(stopping));
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>
    /// Accepts a batch atomically. Producers must keep their event checkpoint unchanged on a
    /// capacity failure. A producer retry keeps the same IDs and expiry. Retired IDs are
    /// recognized until that expiry.
    /// </summary>
    public NotificationEnqueueResult Enqueue(
        string integrationKey, DateTimeOffset expiresAt, IReadOnlyList<NotificationTarget> targets)
        => Enqueue(integrationKey, expiresAt, targets, null);

    internal NotificationEnqueueResult Enqueue(
        string integrationKey, DateTimeOffset expiresAt, IReadOnlyList<NotificationTarget> targets,
        Func<SqliteConnection, SqliteTransaction, bool>? complete)
    {
        var (result, devices) = _pending.Enqueue(integrationKey, expiresAt, targets, complete);
        lock (_workersLock)
        {
            foreach (var deviceId in devices)
            {
                if (_workers.TryGetValue(deviceId, out var worker))
                {
                    worker.Wake.Writer.TryWrite(0);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Drops a producer's undelivered payloads. Stop its enqueue work before calling. Only a frame
    /// already taken for transmission by the connection can still finish its attempt.
    /// </summary>
    public int Purge(string integrationKey)
        => Purge(integrationKey, null);

    internal int Purge(string integrationKey, Action<SqliteConnection, SqliteTransaction>? update)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(integrationKey);
        lock (_dispatchLock)
        {
            var purged = _pending.Purge(integrationKey, update);
            foreach (var attempt in _attempts.Values)
            {
                if (string.Equals(attempt.IntegrationKey, integrationKey, StringComparison.Ordinal))
                {
                    attempt.Delivery.CancelBeforeSending();
                }
            }
            return purged;
        }
    }

    internal void Paired(long deviceId, DeviceConnection session)
    {
        lock (_workersLock)
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested || !session.IsReady)
            {
                return;
            }
            if (!_workers.TryGetValue(deviceId, out var worker))
            {
                worker = new Worker();
                _workers.Add(deviceId, worker);
                worker.Completion = Task.Run(() => RunAsync(deviceId, worker));
            }
            worker.Session = session;
            worker.Wake.Writer.TryWrite(0);
        }
    }

    internal void Disconnected(long deviceId, DeviceConnection session)
    {
        lock (_workersLock)
        {
            if (_workers.TryGetValue(deviceId, out var worker) && ReferenceEquals(worker.Session, session))
            {
                worker.Session = null;
                worker.Wake.Writer.TryWrite(0);
            }
        }
    }

    private async Task RunAsync(long deviceId, Worker worker)
    {
        var stopping = lifetime.ApplicationStopping;
        var shutdownDeadline = _shutdownDeadline.Token;
        DeviceConnection? last = null;
        long cursor = 0;
        long? retire = null;
        try
        {
            while (true)
            {
                try
                {
                    // Finish committing an acknowledged attempt before allowing the replacement
                    // session to see the same row. Retry SQLite errors without another wire send.
                    if (retire is { } sequence)
                    {
                        _pending.Retire(sequence);
                        retire = null;
                    }

                    stopping.ThrowIfCancellationRequested();
                    DeviceConnection? session;
                    lock (_workersLock)
                    {
                        session = worker.Session;
                        if (session is null)
                        {
                            _workers.Remove(deviceId);
                            return;
                        }
                    }
                    if (!ReferenceEquals(last, session))
                    {
                        last = session;
                        cursor = 0;
                    }

                    PendingNotification? pending;
                    DeliveryStart? attempt;
                    lock (_dispatchLock)
                    {
                        pending = _pending.Next(deviceId, cursor);
                        stopping.ThrowIfCancellationRequested();
                        attempt = pending is null ? null : sender.Start(deviceId, session, pending);
                        if (attempt?.Attempt is { } delivery)
                        {
                            _attempts.Add(deviceId, (pending!.IntegrationKey, delivery));
                        }
                    }

                    if (attempt is null || attempt.Kind == DeliveryStartKind.Offline)
                    {
                        await worker.Wake.Reader.ReadAsync(stopping);
                        continue;
                    }
                    if (attempt.Kind == DeliveryStartKind.Busy)
                    {
                        await attempt.WaitForAvailable!.WaitAsync(stopping);
                        continue;
                    }

                    NotificationOutcome outcome;
                    try
                    {
                        outcome = await attempt.Outcome!.WaitAsync(shutdownDeadline);
                    }
                    finally
                    {
                        lock (_dispatchLock)
                        {
                            _attempts.Remove(deviceId);
                        }
                    }
                    // A late receipt has no attempt number. Never start this ID again on the
                    // same socket after NoAnswer, but allow later rows through.
                    cursor = pending!.Sequence;
                    if (outcome is NotificationOutcome.Delivered or NotificationOutcome.Rejected)
                    {
                        retire = cursor;
                    }
                }
                catch (SqliteException ex)
                {
                    LogStorageError(deviceId, ex);
                    await Task.Delay(TimeSpan.FromSeconds(1), time, retire is null ? stopping : shutdownDeadline);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested || shutdownDeadline.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_workersLock)
            {
                if (_workers.TryGetValue(deviceId, out var active) && ReferenceEquals(active, worker))
                {
                    _workers.Remove(deviceId);
                }
            }
        }
    }

    private sealed class Worker
    {
        // A wake means reread committed state. Extra wakes can share the same slot.
        internal Channel<byte> Wake { get; } = Channel.CreateBounded<byte>(1);
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal DeviceConnection? Session { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot drain pending notifications for device {DeviceId}; retrying storage")]
    private partial void LogStorageError(long deviceId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot prune expired notifications; retrying at the next sweep")]
    private partial void LogExpiryError(Exception exception);
}
