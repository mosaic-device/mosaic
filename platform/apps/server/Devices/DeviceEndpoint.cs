using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Mosaic.Device.V1;
using Mosaic.Server.Integrations;

namespace Mosaic.Server.Devices;

/// <summary>
/// <c>/ws/device</c>: the one entry point for first pairing and every reconnect (Device
/// Connection Protocol). A paired credential is authenticated; an unknown one gets a pairing
/// code; a revoked, malformed or unsupported one is rejected before any device access.
/// </summary>
public static class DeviceEndpoint
{
    public const string Path = "/ws/device";

    /// <summary>
    /// Optional upgrade header with the device's saved secret as 64 hex digits, so a paired device
    /// can be recognized before its first frame (Device Connection Protocol, section 1). When
    /// present, the <c>connect</c> frame must carry the same secret.
    /// </summary>
    public const string CredentialHeader = "Mosaic-Device-Credential";

    // Fixed frame limits, part of protocol version 1 (Device Connection Protocol, section 1). They
    // leave room above the generated nanopb sizes, so a field added later still reaches the
    // decoder and is skipped as unknown. They never go down.

    /// <summary>The largest frame the server accepts from a device.</summary>
    public const int MaxDeviceFrameBytes = 512;

    /// <summary>The largest frame a device accepts; the server never sends more.</summary>
    public const int MaxServerFrameBytes = 4096;

    public static void MapDeviceEndpoint(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<DeviceConnectionOptions>();
        var handler = app.Services.GetRequiredService<DeviceConnectionHandler>();
        var devices = app.Services.GetRequiredService<DeviceStore>();
        var budget = app.Services.GetRequiredService<HandshakeBudget>();
        app.Map(Path, async context =>
        {
            // A browser always sends Origin; the device never does. This stops a web page from
            // opening device connections and using up pending pairing slots (section 1).
            if (context.Request.Headers.Origin.Count > 0)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (!TryReadCredential(context.Request.Headers[CredentialHeader], out var presented))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            // Only a paired credential gets a seat of its own. Any other, unknown or revoked, waits
            // with everyone else, so made-up secrets can't take places held for devices. Checked
            // in memory: this runs for anyone, before the budget, so it does no database work.
            var paired = presented is not null && devices.IsPaired(presented) ? presented : null;
            using var slot = budget.TryEnter(paired, out var firstRefusal);
            if (slot is null)
            {
                if (firstRefusal)
                {
                    handler.LogHandshakesFull(options.MaxHandshakes);
                }

                // Before the upgrade, so the device sees a failed connection and retries with backoff.
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                DangerousEnableCompression = false,
                KeepAliveInterval = options.KeepAliveInterval,
                KeepAliveTimeout = options.KeepAliveTimeout,
            });
            await handler.RunAsync(socket, presented, slot);
        });
    }

    /// <summary>
    /// Reads <see cref="CredentialHeader"/> into the secret's hash. True with null when it is
    /// absent; false when it is repeated or isn't exactly 32 bytes as hex.
    /// </summary>
    internal static bool TryReadCredential(StringValues header, out byte[]? secretHash)
    {
        secretHash = null;
        if (header.Count == 0)
        {
            return true;
        }

        Span<byte> secret = stackalloc byte[DeviceSecret.SecretSize];
        var ok = header.Count == 1
            && header[0] is { Length: DeviceSecret.SecretSize * 2 } value
            && Convert.FromHexString(value, secret, out _, out var written) == OperationStatus.Done
            && written == DeviceSecret.SecretSize
            && DeviceSecret.TryHash(secret, out secretHash);
        CryptographicOperations.ZeroMemory(secret);
        if (!ok)
        {
            secretHash = null;
        }

        return ok;
    }
}

/// <summary>Runs one device connection from its first frame until it closes.</summary>
internal sealed partial class DeviceConnectionHandler(
    DeviceConnectionOptions options,
    DevicePairing pairing,
    PairingCodes codes,
    DeviceConnections connections,
    NotificationQueue notifications,
    GitHubReviewActions actions,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    IOptions<HostOptions> host,
    ILogger<DeviceConnectionHandler> logger)
{
    // How long to wait for the device's close reply after the server closes. Real time, so a
    // test clock cannot hold a socket open.
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(1);

    // Left of the host's shutdown limit for handlers to return and the host to finish stopping.
    private static readonly TimeSpan ShutdownMargin = TimeSpan.FromSeconds(1);

    private const int MaxPendingActionResults = 8;
    private static readonly Task<DeviceSignal> NoSignal = new TaskCompletionSource<DeviceSignal>().Task;

    // Completes when the server starts shutting down. One for every connection: a wait made per
    // connection would stay registered on the shutdown token after its connection ended.
    private readonly Task _stopping = Task.Delay(Timeout.Infinite, lifetime.ApplicationStopping);

    // Cancelled once shutdown has used all but ShutdownMargin of the host's limit. Every write and
    // close drain ends by then, even one already under way when shutdown began, so a write
    // timeout that is long next to the shutdown limit can't make the host force connections shut.
    // Never disposed: disposing would cancel its timer, and the host can dispose this handler
    // while a connection is still writing.
    private readonly CancellationToken _shutdownDeadline = ShutdownDeadline(lifetime, host.Value);

    private static CancellationToken ShutdownDeadline(IHostApplicationLifetime lifetime, HostOptions host)
    {
        var source = new CancellationTokenSource();
        if (host.ShutdownTimeout != Timeout.InfiniteTimeSpan)
        {
            var budget = host.ShutdownTimeout - ShutdownMargin;
            lifetime.ApplicationStopping.Register(() => source.CancelAfter(budget > TimeSpan.Zero ? budget : TimeSpan.Zero));
        }

        return source.Token;
    }

    private enum FrameKind
    {
        Binary,
        Text,
        TooLarge,
        Closed,
    }

    private readonly record struct Frame(FrameKind Kind, byte[] Bytes);

    /// <summary>
    /// The socket and its one outstanding receive, which every step waits on together. Every
    /// write goes through <see cref="WriteAsync"/>, one at a time from the connection's loop.
    /// </summary>
    private sealed class Link(WebSocket socket, TimeSpan writeTimeout, CancellationToken shutdownDeadline)
    {
        public WebSocket Socket { get; } = socket;

        public Task<Frame> Receive { get; private set; } = ReceiveAsync(socket);

        /// <summary>Cancelled when shutdown's time for device connections runs out.</summary>
        public CancellationToken ShutdownDeadline { get; } = shutdownDeadline;

        /// <summary>A write ran out of time and the socket was aborted.</summary>
        public bool Stalled { get; private set; }

        /// <summary>Starts reading the next frame once the current one has been handled.</summary>
        public void ReceiveNext() => Receive = ReceiveAsync(Socket);

        /// <summary>
        /// Runs one write within the write timeout, or until the shutdown deadline if that comes
        /// first. Past it the socket is aborted, which ends the write, and this throws
        /// <see cref="WebSocketException"/> as if the device had gone, so nothing else is written
        /// to it.
        /// </summary>
        public async Task WriteAsync(Func<WebSocket, CancellationToken, Task> write)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ShutdownDeadline);
            deadline.CancelAfter(writeTimeout);

            // Cancelling a WebSocket write aborts the socket, but a write still waiting its turn
            // behind a keep-alive ping may only stop waiting. Aborting here ends both.
            var abort = deadline.Token.Register(static socket => ((WebSocket)socket!).Abort(), Socket);
            try
            {
                await write(Socket, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // Handled below.
            }
            finally
            {
                await abort.DisposeAsync();
            }

            // An abort can also let the write finish as if it succeeded. Abort again here: the
            // write may have ended on the cancellation before the registered abort ran, and
            // disposing the registration then drops it.
            if (deadline.IsCancellationRequested)
            {
                Socket.Abort();
                Stalled = true;
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "The device stopped reading.");
            }
        }
    }

    public Task RunAsync(WebSocket socket) => RunAsync(socket, null, null);

    /// <summary>
    /// Runs the connection. <paramref name="presented"/> is the hash of the secret from the
    /// upgrade header, if any; <paramref name="slot"/> is released once the handshake completes.
    /// </summary>
    public async Task RunAsync(WebSocket socket, byte[]? presented, HandshakeSlot? slot)
    {
        var link = new Link(socket, options.WriteTimeout, _shutdownDeadline);
        try
        {
            await RunAsync(link, _stopping, presented, slot);
        }
        catch (WebSocketException)
        {
            // The device went away, missed its pongs, or stopped reading, and the socket was aborted.
        }
        catch (Exception exception)
        {
            LogUnexpectedFailure(exception);
            await CloseAsync(link, WebSocketCloseStatus.InternalServerError);
        }
        finally
        {
            if (link.Stalled && link.ShutdownDeadline.IsCancellationRequested)
            {
                LogStalledAtShutdown();
            }
            else if (link.Stalled)
            {
                LogStalled(options.WriteTimeout);
            }

            slot?.Dispose();

            // Observe the last receive so its failure after close is never unobserved.
            _ = link.Receive.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
    }

    private async Task RunAsync(Link link, Task stopping, byte[]? presented, HandshakeSlot? slot)
    {
        using var handshake = new CancellationTokenSource();
        var deadline = Task.Delay(options.HandshakeTimeout, time, handshake.Token);
        var first = await Task.WhenAny(link.Receive, deadline, stopping);
        await handshake.CancelAsync();
        if (first == stopping)
        {
            await CloseAsync(link, WebSocketCloseStatus.EndpointUnavailable);
            return;
        }

        if (first == deadline)
        {
            await CloseAsync(link, WebSocketCloseStatus.PolicyViolation);
            return;
        }

        var frame = await link.Receive;
        if (!await AcceptsFrameKind(link, frame))
        {
            return;
        }

        link.ReceiveNext();
        DeviceToBackendEnvelope envelope;
        try
        {
            envelope = DeviceToBackendEnvelope.Parser.ParseFrom(frame.Bytes);
        }
        catch (InvalidProtocolBufferException)
        {
            await RejectAsync(link, ConnectionRejectReason.MalformedRequest);
            return;
        }

        var check = ConnectCheck.Check(envelope);
        if (check.Connect is not { } connect)
        {
            LogRejected(check.Rejection!.Value);
            await RejectAsync(link, check.Rejection!.Value);
            return;
        }

        // The upgrade and the first frame must name the same credential, or a seat taken with one
        // secret could carry another.
        if (presented is not null && !CryptographicOperations.FixedTimeEquals(presented, connect.SecretHash))
        {
            LogCredentialMismatch();
            await RejectAsync(link, ConnectionRejectReason.MalformedRequest);
            return;
        }

        // Version and fields are checked; now the credential (section 5). The connection is
        // registered first, so a claim that commits after the credential is read can reach it.
        var connection = connections.Register(connect.SecretHash);
        try
        {
            var admission = pairing.Admit(connect.SecretHash);
            var credential = admission.Credential;
            if (credential.State == CredentialState.Revoked)
            {
                LogRevokedCredential(credential.DeviceId!.Value);
                await RejectAsync(link, ConnectionRejectReason.CredentialRevoked);
                return;
            }

            var code = admission.Code;
            if (credential.State == CredentialState.Paired)
            {
                LogPaired(credential.DeviceId!.Value);
                await SendPairedAsync(link, connection, credential.DeviceId!.Value);
                slot?.Dispose();
            }
            else
            {
                if (code is null)
                {
                    LogPendingLimit(options.MaxPendingPairings);
                    await RejectAsync(link, ConnectionRejectReason.ServerBusy);
                    return;
                }

                LogPending();
                await SendAsync(link, Pending(code));

                // From here the pairing limit bounds it, not the handshake budget.
                slot?.Dispose();
            }

            await ConnectedAsync(link, stopping, connection, connect, code);
        }
        finally
        {
            connections.Unregister(connection);
            if (connection.PairedDeviceId is { } deviceId)
            {
                notifications.Disconnected(deviceId, connection);
            }
        }
    }

    /// <summary>
    /// After the handshake reply. While <paramref name="code"/> is set the device is pending:
    /// any frame from it is a protocol error, and its code is replaced at expiry. Once paired, it
    /// is sent notifications, matches their receipts, and can request notification actions; other
    /// frames this server doesn't handle yet are ignored (section 7).
    /// </summary>
    private async Task ConnectedAsync(
        Link link, Task stopping, DeviceConnection connection, ValidConnect connect, PendingCode? code)
    {
        var signal = connection.NextSignalAsync(CancellationToken.None).AsTask();
        var pendingActions = new Dictionary<(string Request, string Notification, string Action), Task<NotificationActionResult?>>();
        Task actionReady = NoSignal;
        while (true)
        {
            using var expiryCancel = new CancellationTokenSource();
            var expiry = code is null
                ? NoSignal
                : Task.Delay(Until(code), time, expiryCancel.Token);
            await Task.WhenAny(link.Receive, signal, expiry, stopping, actionReady);
            await expiryCancel.CancelAsync();

            // WhenAny favours whichever ready task is listed first, which would let a steady
            // stream of frames hold off a signal or shutdown. Choose by priority instead.
            var next = WakeOrder.Next(stopping.IsCompleted, signal.IsCompleted, expiry.IsCompletedSuccessfully);
            if (next == Wake.Stopping)
            {
                await CloseAsync(link, WebSocketCloseStatus.EndpointUnavailable);
                return;
            }

            if (next == Wake.Frame && actionReady.IsCompleted)
            {
                var completed = pendingActions.First(item => item.Value.IsCompleted);
                pendingActions.Remove(completed.Key);
                actionReady = pendingActions.Count == 0 ? NoSignal : Task.WhenAny(pendingActions.Values);
                if (await completed.Value is { } result)
                {
                    await SendActionResultAsync(link, result);
                }
                continue;
            }

            if (next == Wake.Frame)
            {
                var frame = await link.Receive;
                if (!await AcceptsFrameKind(link, frame))
                {
                    return;
                }

                link.ReceiveNext();
                if (code is not null || ReadAfterPairing(frame) is not { } received)
                {
                    await RejectAsync(link, ConnectionRejectReason.MalformedRequest);
                    return;
                }

                if (received.PayloadCase == DeviceToBackendEnvelope.PayloadOneofCase.NotificationReceipt)
                {
                    connection.Resolve(received.NotificationReceipt);
                }
                else if (received.NotificationActionRequest is { } request && connection.PairedDeviceId is { } deviceId
                    && NotificationRules.ValidActionRequest(request))
                {
                    var key = (request.RequestId, request.NotificationId, request.ActionId);
                    if (pendingActions.ContainsKey(key))
                    {
                        continue;
                    }
                    if (pendingActions.Count == MaxPendingActionResults)
                    {
                        await SendActionResultAsync(link, GitHubReviewActions.Busy(request));
                    }
                    else
                    {
                        // The server owns the accepted action even if this socket closes. This loop alone writes its result.
                        pendingActions.Add(key, Task.Run(() => actions.HandleAsync(deviceId, request)));
                        actionReady = Task.WhenAny(pendingActions.Values);
                    }
                }

                continue;
            }

            if (next == Wake.Signal)
            {
                switch (await signal)
                {
                    case DeviceSignal.Paired when code is not null:
                        code = null;
                        await SendPairedAsync(link, connection, connection.ClaimedDeviceId);
                        break;
                    case DeviceSignal.Deliver when connection.TakeToSend() is { } delivery:
                        await SendAsync(link, new BackendToDeviceEnvelope { Notification = delivery.Notification });
                        break;
                    case DeviceSignal.Revoked:
                        await RejectAsync(link, ConnectionRejectReason.CredentialRevoked);
                        return;
                    case DeviceSignal.Replaced:
                        await CloseAsync(link, WebSocketCloseStatus.NormalClosure);
                        return;
                }

                signal = connection.NextSignalAsync(CancellationToken.None).AsTask();
                continue;
            }

            // The code expired while the device was connected. A claim may have just committed.
            var admission = pairing.Admit(connect.SecretHash);
            switch (admission.Credential.State)
            {
                case CredentialState.Paired:
                    code = null;
                    await SendPairedAsync(link, connection, admission.Credential.DeviceId!.Value);
                    break;
                case CredentialState.Revoked:
                    await RejectAsync(link, ConnectionRejectReason.CredentialRevoked);
                    return;
                default:
                    code = admission.Code;
                    if (code is null)
                    {
                        LogPendingLimit(options.MaxPendingPairings);
                        await RejectAsync(link, ConnectionRejectReason.ServerBusy);
                        return;
                    }

                    await SendAsync(link, Pending(code));
                    break;
            }
        }
    }

    /// <summary>Closes for a text frame (1003), an oversized one (1009) or the device's own close.</summary>
    private static async Task<bool> AcceptsFrameKind(Link link, Frame frame)
    {
        switch (frame.Kind)
        {
            case FrameKind.Binary:
                return true;
            case FrameKind.Text:
                await CloseAsync(link, WebSocketCloseStatus.InvalidMessageType);
                return false;
            case FrameKind.TooLarge:
                await CloseAsync(link, WebSocketCloseStatus.MessageTooBig);
                return false;
            default:
                await CloseAsync(link, WebSocketCloseStatus.NormalClosure);
                return false;
        }
    }

    /// <summary>
    /// After <c>paired</c>, any decodable frame other than a second <c>connect</c> is accepted:
    /// receipts and actions are dispatched and anything this server doesn't handle yet is
    /// ignored (section 7). Null means the frame is a protocol error.
    /// </summary>
    private static DeviceToBackendEnvelope? ReadAfterPairing(Frame frame)
    {
        try
        {
            var envelope = DeviceToBackendEnvelope.Parser.ParseFrom(frame.Bytes);
            return envelope.PayloadCase == DeviceToBackendEnvelope.PayloadOneofCase.Connect ? null : envelope;
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    /// <summary>Sends <c>paired</c>; from then on the connection may be sent notifications.</summary>
    private async Task SendPairedAsync(Link link, DeviceConnection connection, long deviceId)
    {
        await SendAsync(link, new BackendToDeviceEnvelope { Paired = new DevicePaired() });
        connection.MarkReady();
        connection.PairedDeviceId = deviceId;
        notifications.Paired(deviceId, connection);
    }

    private TimeSpan Until(PendingCode code)
    {
        // PairingCodes treats a code with under a second left as expired.
        var remaining = code.ExpiresAt - time.GetUtcNow() - TimeSpan.FromSeconds(1);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private BackendToDeviceEnvelope Pending(PendingCode code) => new()
    {
        PairingPending = new PairingPending { Code = code.Code, ExpiresInSeconds = (uint)codes.SecondsLeft(code) },
    };

    /// <summary>Sends <c>rejected</c>, then closes: 1000 after a revocation, 1008 otherwise (section 5).</summary>
    private static async Task RejectAsync(Link link, ConnectionRejectReason reason)
    {
        await SendAsync(link, new BackendToDeviceEnvelope { Rejected = new ConnectionRejected { Reason = reason } });
        await CloseAsync(
            link,
            reason == ConnectionRejectReason.CredentialRevoked ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation);
    }

    private static Task SendActionResultAsync(Link link, NotificationActionResult result) =>
        NotificationRules.Check(result) is null
            ? SendAsync(link, new BackendToDeviceEnvelope { NotificationActionResult = result })
            : Task.CompletedTask;

    private static async Task SendAsync(Link link, BackendToDeviceEnvelope envelope)
    {
        var bytes = envelope.ToByteArray();
        if (bytes.Length > DeviceEndpoint.MaxServerFrameBytes)
        {
            throw new InvalidOperationException($"A server frame of {bytes.Length} bytes exceeds the device's limit.");
        }

        await link.WriteAsync((socket, token) =>
            socket.SendAsync((ReadOnlyMemory<byte>)bytes, WebSocketMessageType.Binary, endOfMessage: true, token).AsTask());
    }

    /// <summary>
    /// Sends the close frame and waits briefly for the device's reply. Takes at most the write
    /// timeout plus <see cref="CloseGrace"/> from start to finish, and never past the shutdown
    /// deadline.
    /// </summary>
    private static async Task CloseAsync(Link link, WebSocketCloseStatus status)
    {
        if (link.Socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            await link.WriteAsync((socket, token) => socket.CloseOutputAsync(status, null, token));

            // Give the device a moment to answer, so the close frame isn't lost to an abort. Frames
            // it sent before seeing the close are read and dropped until its close arrives: closing
            // with unread data resets the connection, which can discard what was just sent to it.
            // The deadline is checked before each frame, since WhenAny would favour a frame that is
            // already waiting and a device that never stops sending would hold the socket open.
            // Cancelling ends the delay, which ends the drain.
            var grace = Task.Delay(CloseGrace, link.ShutdownDeadline);
            while (true)
            {
                await Task.WhenAny(link.Receive, grace);
                if (grace.IsCompleted || (await link.Receive).Kind == FrameKind.Closed)
                {
                    break;
                }

                link.ReceiveNext();
            }
        }
        catch (WebSocketException)
        {
            // Already gone, or stopped reading before the close frame could be written.
        }
    }

    /// <summary>
    /// Reads one whole message, up to <see cref="DeviceEndpoint.MaxDeviceFrameBytes"/>. Not
    /// cancellable: cancelling a WebSocket receive aborts the socket, and the server must still
    /// be able to send its close code.
    /// </summary>
    private static async Task<Frame> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[DeviceEndpoint.MaxDeviceFrameBytes + 1];
        var count = 0;
        while (true)
        {
            if (count == buffer.Length)
            {
                return new Frame(FrameKind.TooLarge, []);
            }

            var result = await socket.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None);
            switch (result.MessageType)
            {
                case WebSocketMessageType.Close:
                    return new Frame(FrameKind.Closed, []);
                case WebSocketMessageType.Text:
                    return new Frame(FrameKind.Text, []);
            }

            count += result.Count;
            if (count > DeviceEndpoint.MaxDeviceFrameBytes)
            {
                return new Frame(FrameKind.TooLarge, []);
            }

            if (result.EndOfMessage)
            {
                return new Frame(FrameKind.Binary, buffer[..count]);
            }
        }
    }

    // Secrets and pairing codes are never logged.
    [LoggerMessage(Level = LogLevel.Information, Message = "Paired device {DeviceId} connected")]
    private partial void LogPaired(long deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "An unpaired device is waiting to be claimed")]
    private partial void LogPending();

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected a device connection: {Reason}")]
    private partial void LogRejected(ConnectionRejectReason reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected removed device {DeviceId}")]
    private partial void LogRevokedCredential(long deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected an unpaired device: {Limit} pairing codes are already live")]
    private partial void LogPendingLimit(int limit);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected a device connection: its upgrade header and connect frame named different credentials")]
    private partial void LogCredentialMismatch();

    /// <summary>Logged once each time the budget fills, not for every refusal, so a flood can't flood the log.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Refusing device connections: {Limit} are already waiting to finish their handshake")]
    internal partial void LogHandshakesFull(int limit);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped a device connection that stopped reading: a write took over {Timeout}")]
    private partial void LogStalled(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped a device connection at shutdown: a write was still waiting when shutdown's time ran out")]
    private partial void LogStalledAtShutdown();

    [LoggerMessage(Level = LogLevel.Error, Message = "Device connection failed unexpectedly")]
    private partial void LogUnexpectedFailure(Exception exception);
}
