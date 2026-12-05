using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mosaic.Device.V1;
using Mosaic.Server.Data;
using Mosaic.Server.Devices;

namespace Mosaic.Server.Tests.Devices;

/// <summary>Exercises durable producer delivery with SQLite and real device WebSockets.</summary>
public sealed class NotificationQueueTests : IDisposable
{
    private readonly DeviceApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task AnOfflineNotificationSurvivesRestartAndAConfirmedIdSurvivesAProducerRetry()
    {
        var device = TestDevice.Create();
        long id;
        Notification expected;
        // Dispose the original host without erasing its database.
        await using (var original = new DeviceApiFactory(directory: _factory.Directory))
        {
            id = original.Pair(device);
            expected = Notice(original, "review");
            expected.Actions.Add(new NotificationAction
            {
                ActionId = "approve",
                Label = "Approve",
                RunningText = "Approving…",
                SuccessText = "Approved ✓",
                RequiresConfirmation = true,
            });
            Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(original, id, expected));
            expected.Title = "Change made after enqueue";
        }

        await using (var restarted = new DeviceApiFactory(directory: _factory.Directory))
        {
            await using var socket = await ConnectPairedAsync(restarted, device);
            var received = await ReceiveAsync(socket, "review");
            Assert.Equal("Notification review", received.Title);
            Assert.Equal(expected.OccurredAt, received.OccurredAt);
            Assert.Equal(Assert.Single(expected.Actions), Assert.Single(received.Actions));
            await ReceiptAsync(socket, "review");
            await WaitUntilAsync(() => Pending(restarted, id) == 0);
        }

        await using var reopened = new DeviceApiFactory(directory: _factory.Directory);
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(reopened, id, expected));
        Assert.Equal(0, Pending(reopened, id));
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(reopened, id, Notice(reopened, "next")));
        await using var reconnected = await ConnectPairedAsync(reopened, device);
        await ReceiveAsync(reconnected, "next");
        await ReceiptAsync(reconnected, "next");
        await WaitUntilAsync(() => Pending(reopened, id) == 0);
    }

    [Fact]
    public async Task TimeoutLetsLaterRowsThroughAndReconnectReplaysTheOriginalIdInOrder()
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "first"), Notice(_factory, "second")));

        await using var socket = await ConnectPairedAsync(_factory, device);
        await ReceiveAsync(socket, "first");
        var next = socket.ReceiveAsync();
        Assert.False(next.IsCompleted);
        _factory.Time.Advance(NotificationDelivery.ReceiptTimeout);
        Assert.Equal("second", (await next).Notification.Id);
        await ReceiptAsync(socket, "first"); // A late receipt cannot settle second or retire first.
        await ReceiptAsync(socket, "second");
        await WaitUntilAsync(() => Pending(_factory, id) == 1);
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "third")));
        await ReceiveAsync(socket, "third");

        // Replace the old connection while the third notification is still in flight.
        await using var replacement = await ConnectPairedAsync(_factory, device);
        await ReceiveAsync(replacement, "first");
        await ReceiptAsync(replacement, "first", NotificationReceiptStatus.Duplicate);
        await ReceiveAsync(replacement, "third");
        await ReceiptAsync(replacement, "third", NotificationReceiptStatus.Invalid);
        await WaitUntilAsync(() => Pending(_factory, id) == 0);

        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "fourth")));
        await ReceiveAsync(replacement, "fourth");
        await ReceiptAsync(replacement, "fourth");
        await WaitUntilAsync(() => Pending(_factory, id) == 0);
    }

    [Fact]
    public async Task AClaimWakesTheQueueAndAnAdminTestSendDoesNotDropQueuedRows()
    {
        var token = await _factory.SignInAsync();
        var device = TestDevice.Create();
        await using var socket = await _factory.ConnectAsync(device);
        var pending = await socket.HandshakeAsync();
        var claim = _factory.Claim(pending.PairingPending.Code);
        var id = claim.Device!.Id;
        Assert.NotNull((await socket.ReceiveAsync()).Paired);

        using var client = _factory.CreateClient();
        using var request = DeviceApiFactory.Json(HttpMethod.Post, $"/api/devices/{id}/test-notification", "", token);
        var test = client.SendAsync(request, TestContext.Current.CancellationToken);
        var direct = (await socket.ReceiveAsync()).Notification;
        Assert.StartsWith("test-", direct.Id);
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "queued")));
        Assert.Equal(1, Pending(_factory, id));
        await ReceiptAsync(socket, direct.Id);
        using var response = await test;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await ReceiveAsync(socket, "queued");
        await ReceiptAsync(socket, "queued");
        await WaitUntilAsync(() => Pending(_factory, id) == 0);
    }

    [Fact]
    public async Task RevocationAndIntegrationPurgeRemoveOnlyTheIntendedRows()
    {
        var removed = _factory.Pair(TestDevice.Create());
        var retainedDevice = TestDevice.Create();
        var retained = _factory.Pair(retainedDevice);
        var queue = Queue(_factory);
        var expires = _factory.Time.GetUtcNow().AddHours(1);
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", expires,
            [new(removed, Notice(_factory, "removed")), new(retained, Notice(_factory, "purged"))]));
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("other", expires, [new(retained, Notice(_factory, "kept"))]));
        Assert.NotNull(_factory.Devices.Revoke(removed));
        Assert.Equal(0, Pending(_factory, removed));
        Assert.Equal(NotificationEnqueueResult.DeviceUnavailable, queue.Enqueue("github", expires,
            [new(retained, Notice(_factory, "rolled-back")), new(removed, Notice(_factory, "revoked"))]));
        Assert.Equal(1, queue.Purge("github"));

        await using var socket = await ConnectPairedAsync(_factory, retainedDevice);
        await ReceiveAsync(socket, "kept");
        await ReceiptAsync(socket, "kept");
        await WaitUntilAsync(() => Pending(_factory, retained) == 0);
    }

    [Fact]
    public async Task CapacityPreservesAcceptedRowsAndExpiryRecoversSpace()
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        var queue = Queue(_factory);
        var expires = _factory.Time.GetUtcNow().AddMinutes(1);
        var batch = Enumerable.Range(0, PendingNotifications.MaxPendingPerDevice)
            .Select(index => new NotificationTarget(id, Notice(_factory, $"full-{index}"))).ToArray();
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", expires, batch));
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", expires, [batch[0]]));
        Assert.Equal(NotificationEnqueueResult.QueueFull, Enqueue(_factory, id, Notice(_factory, "overflow")));
        Assert.Equal(PendingNotifications.MaxPendingPerDevice, Pending(_factory, id));

        _factory.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(NotificationEnqueueResult.Expired, queue.Enqueue("github", expires, [batch[0]]));
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "fresh")));
        Assert.Equal(1, Pending(_factory, id));
        await using var socket = await ConnectPairedAsync(_factory, device);
        await ReceiveAsync(socket, "fresh");
        await ReceiptAsync(socket, "fresh");
        await WaitUntilAsync(() => Pending(_factory, id) == 0);
    }

    [Fact]
    public async Task DisconnectPurgeSkipsAWaitingRowOnALiveConnection()
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        var queue = Queue(_factory);
        var expires = _factory.Time.GetUtcNow().AddHours(1);
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("other", expires, [new(id, Notice(_factory, "first"))]));
        await using var socket = await ConnectPairedAsync(_factory, device);
        await ReceiveAsync(socket, "first");
        Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "purged")));
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("other", expires, [new(id, Notice(_factory, "next"))]));
        Assert.Equal(1, queue.Purge("github"));

        await ReceiptAsync(socket, "first");
        await ReceiveAsync(socket, "next");
        await ReceiptAsync(socket, "next");
        await WaitUntilAsync(() => Pending(_factory, id) == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurgeCancelsAHandedOffAttemptOnlyUntilTheConnectionTakesIt(bool taken)
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        var queue = Queue(_factory);
        var session = _factory.Connections.Register(device.SecretHash);
        session.MarkReady();
        queue.Paired(id, session);

        try
        {
            var notice = Notice(_factory, "purged");
            Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, notice));
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(DeviceSignal.Deliver, await session.NextSignalAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            if (taken)
            {
                Assert.Equal("purged", session.TakeToSend()?.Notification.Id);
            }

            Assert.Equal(1, queue.Purge("github"));
            Assert.Null(session.TakeToSend());
            if (taken)
            {
                Assert.Equal("purged", session.Awaiting?.Notification.Id);
                session.Resolve(new NotificationReceipt { NotificationId = "purged", Status = NotificationReceiptStatus.Stored });
            }
            await WaitUntilAsync(() => session.Awaiting is null);
            Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, notice));
            Assert.Equal(0, Pending(_factory, id));
        }
        finally
        {
            _factory.Connections.Unregister(session);
            queue.Disconnected(id, session);
        }
    }

    [Fact]
    public async Task GracefulShutdownWaitsForAStartedAttemptAndCommitsItsReceipt()
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        var queue = Queue(_factory);
        var session = _factory.Connections.Register(device.SecretHash);
        session.MarkReady();
        queue.Paired(id, session);

        try
        {
            Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "in-flight")));
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(DeviceSignal.Deliver, await session.NextSignalAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("in-flight", session.TakeToSend()?.Notification.Id);

            _factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var stopped = ((IHostedService)queue).StopAsync(budget.Token);
            var receiptDelay = Task.Delay(TimeSpan.FromMilliseconds(100), token);
            Assert.Same(receiptDelay, await Task.WhenAny(stopped, receiptDelay));
            session.Resolve(new NotificationReceipt { NotificationId = "in-flight", Status = NotificationReceiptStatus.Stored });
            await stopped;
            Assert.Equal(0, Pending(_factory, id));
        }
        finally
        {
            _factory.Connections.Unregister(session);
            queue.Disconnected(id, session);
        }
    }

    [Fact]
    public async Task ExpiredRowsAreRemovedEvenIfTheDeviceAndProducerRemainIdle()
    {
        var id = _factory.Pair(TestDevice.Create());
        var queue = Queue(_factory);
        var expires = _factory.Time.GetUtcNow().AddSeconds(1);
        Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", expires, [new(id, Notice(_factory, "expires"))]));
        Assert.Equal(1, Pending(_factory, id));

        _factory.Time.Advance(NotificationQueue.ExpirySweepInterval);
        await WaitUntilAsync(() => Pending(_factory, id) == 0);
    }

    [Fact]
    public async Task ConnectionSkipsAHandedOffFrameThatExpiresBeforeTransmission()
    {
        var device = TestDevice.Create();
        var id = _factory.Pair(device);
        var queue = Queue(_factory);
        var session = _factory.Connections.Register(device.SecretHash);
        session.MarkReady();
        queue.Paired(id, session);

        try
        {
            var expires = _factory.Time.GetUtcNow().AddSeconds(1);
            Assert.Equal(NotificationEnqueueResult.Accepted, queue.Enqueue("github", expires, [new(id, Notice(_factory, "expires"))]));
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(DeviceSignal.Deliver, await session.NextSignalAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.True(session.Awaiting?.TimeLeft > TimeSpan.Zero);
            _factory.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.Null(session.TakeToSend());

            Assert.Equal(NotificationEnqueueResult.Accepted, Enqueue(_factory, id, Notice(_factory, "fresh")));
            Assert.Equal(DeviceSignal.Deliver, await session.NextSignalAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal("fresh", session.TakeToSend()?.Notification.Id);
            session.Resolve(new NotificationReceipt { NotificationId = "fresh", Status = NotificationReceiptStatus.Stored });
            await WaitUntilAsync(() => Pending(_factory, id) == 0);
        }
        finally
        {
            _factory.Connections.Unregister(session);
            queue.Disconnected(id, session);
        }
    }

    private static NotificationQueue Queue(DeviceApiFactory factory) =>
        factory.Services.GetRequiredService<NotificationQueue>();

    private static NotificationEnqueueResult Enqueue(DeviceApiFactory factory, long deviceId, params Notification[] notices) =>
        Queue(factory).Enqueue("github", factory.Time.GetUtcNow().AddHours(1),
            notices.Select(notice => new NotificationTarget(deviceId, notice)).ToArray());

    private static Notification Notice(DeviceApiFactory factory, string id) => new()
    {
        Id = id,
        Priority = NotificationPriority.Normal,
        Source = "GitHub",
        Title = $"Notification {id}",
        OccurredAt = factory.Time.GetUtcNow().ToUnixTimeSeconds(),
    };

    private static long Pending(DeviceApiFactory factory, long deviceId)
    {
        using var connection = factory.Services.GetRequiredService<MosaicDatabase>().OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pending_notifications WHERE device_id = $device AND payload IS NOT NULL";
        command.Parameters.AddWithValue("$device", deviceId);
        return (long)command.ExecuteScalar()!;
    }

    private static async Task<FakeDevice> ConnectPairedAsync(DeviceApiFactory factory, TestDevice device)
    {
        var socket = await factory.ConnectAsync(device);
        Assert.NotNull((await socket.HandshakeAsync()).Paired);
        return socket;
    }

    private static async Task<Notification> ReceiveAsync(FakeDevice socket, string id)
    {
        var notice = (await socket.ReceiveAsync()).Notification;
        Assert.NotNull(notice);
        Assert.Equal(id, notice.Id);
        return notice;
    }

    private static Task ReceiptAsync(FakeDevice socket, string id, NotificationReceiptStatus status = NotificationReceiptStatus.Stored) =>
        socket.SendAsync(new DeviceToBackendEnvelope
        {
            NotificationReceipt = new NotificationReceipt { NotificationId = id, Status = status },
        });

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
