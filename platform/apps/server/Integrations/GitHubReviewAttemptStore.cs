using Microsoft.Data.Sqlite;
using Mosaic.Device.V1;
using Mosaic.Server.Data;

namespace Mosaic.Server.Integrations;

internal sealed record ReviewTarget(string AccountId, string Repository, int PullNumber, long ExpiresAt);
internal sealed record ReviewSubmission(long Device, string RequestId, long StartedAt, long? PriorApprovalId);
internal sealed record ReviewAttempt(string NotificationId, string ActionId, NotificationActionOutcome? Outcome, string Reason,
    ReviewSubmission? Submission);

internal sealed class GitHubReviewAttemptStore(MosaicDatabase database, TimeProvider time)
{
    internal ReviewTarget? FindTarget(long device, string notification)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT t.account_id, t.repository, t.pull_number, t.expires_at
            FROM github_review_notification_targets t
            JOIN devices d ON d.id = t.device_id
            JOIN integrations i ON i.id = t.integration_id AND i.account_id = t.account_id
            WHERE t.device_id = $device AND t.notification_id = $notification
              AND t.expires_at > $now AND d.revoked_at IS NULL
            """);
        BindTarget(command, device, notification);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)) : null;
    }

    internal ReviewAttempt? Read(long device, string requestId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT a.notification_id, a.action_id, a.outcome, a.reason, a.submitted_at, a.prior_approval_id
            FROM github_review_attempts a
            JOIN devices d ON d.id = a.device_id AND d.revoked_at IS NULL
            JOIN integrations i ON i.id = 'github' AND i.account_id = a.account_id
            WHERE a.device_id = $device AND a.request_id = $request AND a.expires_at > $now
            """);
        BindRequest(command, device, requestId);
        command.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : (NotificationActionOutcome)reader.GetInt32(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : new(device, requestId, reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetInt64(5))) : null;
    }

    internal bool Begin(long device, NotificationActionRequest request, ReviewTarget target)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var prune = connection.CreateCommand("DELETE FROM github_review_attempts WHERE expires_at <= $now", transaction);
        var now = time.GetUtcNow();
        prune.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        prune.ExecuteNonQuery();
        using var command = connection.CreateCommand("""
            INSERT INTO github_review_attempts
                (device_id, request_id, notification_id, action_id, account_id, repository, pull_number, expires_at)
            SELECT t.device_id, $request, t.notification_id, $action, t.account_id, t.repository, t.pull_number, $expiry
            FROM github_review_notification_targets t
            JOIN devices d ON d.id = t.device_id AND d.revoked_at IS NULL
            JOIN integrations i ON i.id = t.integration_id AND i.account_id = t.account_id
            WHERE t.device_id = $device AND t.notification_id = $notification AND t.expires_at > $now
              AND t.account_id = $account AND t.repository = $repository AND t.pull_number = $pull
            ON CONFLICT (device_id, request_id) DO NOTHING
            """, transaction);
        BindTarget(command, device, request.NotificationId);
        BindPull(command, target);
        command.Parameters.AddWithValue("$request", request.RequestId);
        command.Parameters.AddWithValue("$action", request.ActionId);
        // Keep an ambiguous write guarded even if its original notification expires soon after the POST.
        command.Parameters.AddWithValue("$expiry", Math.Max(target.ExpiresAt, now.AddHours(24).ToUnixTimeSeconds()));
        var inserted = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return inserted;
    }

    internal ReviewSubmission? FindUncertainSubmission(ReviewTarget target)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT device_id, request_id, submitted_at, prior_approval_id
            FROM github_review_attempts WHERE account_id = $account AND repository = $repository COLLATE NOCASE
                AND pull_number = $pull AND uncertain = 1 AND expires_at > $now
            ORDER BY submitted_at DESC LIMIT 1
            """);
        BindPull(command, target);
        command.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3)) : null;
    }

    internal ReviewSubmission? StartSubmission(long device, NotificationActionRequest request, ReviewTarget target, string generation,
        long? priorApprovalId, ReviewSubmission? reconciled)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (reconciled is not null)
        {
            // The negative reconciliation and the replacement claim are one local state transition.
            using var release = connection.CreateCommand("""
                UPDATE github_review_attempts SET uncertain = 0
                WHERE device_id = $device AND request_id = $request AND submitted_at = $started AND uncertain = 1
                """, transaction);
            BindRequest(release, reconciled.Device, reconciled.RequestId);
            release.Parameters.AddWithValue("$started", reconciled.StartedAt);
            release.ExecuteNonQuery();
        }

        var started = time.GetUtcNow().ToUnixTimeSeconds();
        using var command = connection.CreateCommand("""
            UPDATE github_review_attempts SET uncertain = 1, submitted_at = $started, prior_approval_id = $prior
            WHERE device_id = $device AND request_id = $request AND outcome IS NULL AND submitted_at IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM github_review_attempts WHERE account_id = $account AND repository = $repository COLLATE NOCASE
                      AND pull_number = $pull AND uncertain = 1 AND expires_at > $now)
              AND EXISTS (
                  SELECT 1 FROM github_review_notification_targets t
                  JOIN devices d ON d.id = t.device_id AND d.revoked_at IS NULL
                  JOIN integrations i ON i.id = t.integration_id AND i.account_id = t.account_id
                  WHERE t.device_id = $device AND t.notification_id = $notification AND t.expires_at > $now
                    AND t.account_id = $account AND t.repository = $repository AND t.pull_number = $pull
                    AND i.generation = $generation AND i.rejected = 0)
            """, transaction);
        BindTarget(command, device, request.NotificationId);
        BindPull(command, target);
        command.Parameters.AddWithValue("$request", request.RequestId);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$started", started);
        command.Parameters.AddWithValue("$prior", (object?)priorApprovalId ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1)
        {
            return null;
        }
        transaction.Commit();
        return new(device, request.RequestId, started, priorApprovalId);
    }

    internal void Finish(long device, NotificationActionResult result, bool keepUncertain, ReviewSubmission? confirmed)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand("""
            UPDATE github_review_attempts SET outcome = $outcome, reason = $reason, uncertain = uncertain AND $keep
            WHERE device_id = $device AND request_id = $request AND outcome IS NULL
            """, transaction);
        BindRequest(command, device, result.RequestId);
        command.Parameters.AddWithValue("$outcome", (int)result.Outcome);
        command.Parameters.AddWithValue("$reason", result.Reason);
        command.Parameters.AddWithValue("$keep", keepUncertain);
        command.ExecuteNonQuery();
        if (confirmed is not null)
        {
            using var resolve = connection.CreateCommand("""
                UPDATE github_review_attempts SET uncertain = 0, outcome = COALESCE(outcome, $success)
                WHERE device_id = $device AND request_id = $request AND submitted_at = $started AND uncertain = 1
                """, transaction);
            BindRequest(resolve, confirmed.Device, confirmed.RequestId);
            resolve.Parameters.AddWithValue("$started", confirmed.StartedAt);
            resolve.Parameters.AddWithValue("$success", (int)NotificationActionOutcome.Succeeded);
            resolve.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private void BindTarget(SqliteCommand command, long device, string notification)
    {
        command.Parameters.AddWithValue("$device", device);
        command.Parameters.AddWithValue("$notification", notification);
        command.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeSeconds());
    }

    private static void BindRequest(SqliteCommand command, long device, string request)
    {
        command.Parameters.AddWithValue("$device", device);
        command.Parameters.AddWithValue("$request", request);
    }

    private static void BindPull(SqliteCommand command, ReviewTarget target)
    {
        command.Parameters.AddWithValue("$account", target.AccountId);
        command.Parameters.AddWithValue("$repository", target.Repository);
        command.Parameters.AddWithValue("$pull", target.PullNumber);
    }
}
