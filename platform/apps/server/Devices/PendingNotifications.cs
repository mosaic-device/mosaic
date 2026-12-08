using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Mosaic.Device.V1;
using Mosaic.Server.Data;

namespace Mosaic.Server.Devices;

public sealed record NotificationTarget(long DeviceId, Notification Notification);

public enum NotificationEnqueueResult
{
    Accepted,
    Expired,
    DeviceUnavailable,
    QueueFull,
    ProducerUnavailable,
}

internal sealed record PendingNotification(long Sequence, string IntegrationKey, long ExpiresAt, Notification Notification);

/// <summary>Durable producer queue, independent of the live socket and provider.</summary>
internal sealed class PendingNotifications(MosaicDatabase database, TimeProvider time)
{
    internal const int MaxPendingPerDevice = 256;

    internal (NotificationEnqueueResult Result, IReadOnlyCollection<long> Devices) Enqueue(
        string integrationKey, DateTimeOffset expiresAt, IReadOnlyList<NotificationTarget> targets,
        Func<SqliteConnection, SqliteTransaction, bool>? complete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(integrationKey);
        var payloads = targets.Select(target =>
        {
            var notification = target.Notification.Clone();
            if (NotificationRules.Check(notification) is { } problem)
            {
                throw new ArgumentException(problem, nameof(targets));
            }
            return (target.DeviceId, notification.Id, Bytes: notification.ToByteArray());
        }).ToArray();

        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var expires = expiresAt.ToUnixTimeMilliseconds();
        if (expires <= now)
        {
            return (NotificationEnqueueResult.Expired, Array.Empty<long>());
        }

        PruneExpired(connection, now, transaction);

        using var admit = connection.CreateCommand("""
            SELECT
                EXISTS(SELECT 1 FROM devices WHERE id = $device AND revoked_at IS NULL),
                EXISTS(SELECT 1 FROM pending_notifications WHERE device_id = $device AND notification_id = $id),
                (SELECT COUNT(*) FROM pending_notifications WHERE device_id = $device AND payload IS NOT NULL)
            """, transaction);
        var admitDevice = admit.Parameters.Add("$device", SqliteType.Integer);
        var admitId = admit.Parameters.Add("$id", SqliteType.Text);
        using var insert = connection.CreateCommand("""
            INSERT INTO pending_notifications (device_id, notification_id, integration_key, expires_at, payload)
            VALUES ($device, $id, $integration, $expires, $payload)
            """, transaction);
        insert.Parameters.AddWithValue("$integration", integrationKey);
        insert.Parameters.AddWithValue("$expires", expires);
        var insertDevice = insert.Parameters.Add("$device", SqliteType.Integer);
        var insertId = insert.Parameters.Add("$id", SqliteType.Text);
        var insertPayload = insert.Parameters.Add("$payload", SqliteType.Blob);

        HashSet<long> devices = [];
        foreach (var payload in payloads)
        {
            admitDevice.Value = payload.DeviceId;
            admitId.Value = payload.Id;
            bool duplicate;
            using (var reader = admit.ExecuteReader())
            {
                reader.Read();
                if (!reader.GetBoolean(0))
                {
                    return (NotificationEnqueueResult.DeviceUnavailable, Array.Empty<long>());
                }
                duplicate = reader.GetBoolean(1);
                if (!duplicate && reader.GetInt64(2) >= MaxPendingPerDevice)
                {
                    return (NotificationEnqueueResult.QueueFull, Array.Empty<long>());
                }
            }
            if (!duplicate)
            {
                insertDevice.Value = payload.DeviceId;
                insertId.Value = payload.Id;
                insertPayload.Value = payload.Bytes;
                insert.ExecuteNonQuery();
            }
            devices.Add(payload.DeviceId);
        }
        // Producer state and queue rows commit together. A stale producer rolls the batch back.
        if (complete is not null && !complete(connection, transaction))
        {
            return (NotificationEnqueueResult.ProducerUnavailable, Array.Empty<long>());
        }
        transaction.Commit();
        return (NotificationEnqueueResult.Accepted, devices);
    }

    internal PendingNotification? Next(long deviceId, long after)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT sequence, integration_key, expires_at, payload FROM pending_notifications
            WHERE device_id = $device AND sequence > $after AND expires_at > $now
              AND payload IS NOT NULL
              AND EXISTS (SELECT 1 FROM devices WHERE id = $device AND revoked_at IS NULL)
            ORDER BY sequence LIMIT 1
            """);
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeMilliseconds());
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new PendingNotification(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
                Notification.Parser.ParseFrom((byte[])reader[3]))
            : null;
    }

    // Retain only the ID and queue metadata through the original expiry, so a producer
    // replay after a receipt or purge cannot reinsert this notification.
    internal void Retire(long sequence)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("UPDATE pending_notifications SET payload = NULL WHERE sequence = $sequence");
        command.Parameters.AddWithValue("$sequence", sequence);
        command.ExecuteNonQuery();
    }

    internal int Purge(string integrationKey, Action<SqliteConnection, SqliteTransaction>? update)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        update?.Invoke(connection, transaction);
        using var command = connection.CreateCommand("""
            UPDATE pending_notifications SET payload = NULL WHERE integration_key = $integration AND payload IS NOT NULL
            """, transaction);
        command.Parameters.AddWithValue("$integration", integrationKey);
        var count = command.ExecuteNonQuery();
        transaction.Commit();
        return count;
    }

    internal void PruneExpired()
    {
        using var connection = database.OpenConnection();
        PruneExpired(connection, time.GetUtcNow().ToUnixTimeMilliseconds());
    }

    private static void PruneExpired(SqliteConnection connection, long now, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand("DELETE FROM pending_notifications WHERE expires_at <= $now", transaction);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
    }
}
