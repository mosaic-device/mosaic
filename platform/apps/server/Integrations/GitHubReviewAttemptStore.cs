using Microsoft.Data.Sqlite;
using Mosaic.Device.V1;
using Mosaic.Server.Data;

namespace Mosaic.Server.Integrations;

internal sealed record ReviewTarget(string AccountId, string Repository, int PullNumber, long ExpiresAt);
internal sealed record ReviewAttempt(string NotificationId, string ActionId, NotificationActionOutcome? Outcome, string Reason);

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
            SELECT notification_id, action_id, outcome, reason
            FROM github_review_attempts WHERE device_id = $device AND request_id = $request
            """);
        BindRequest(command, device, requestId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : (NotificationActionOutcome)reader.GetInt32(2), reader.GetString(3)) : null;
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

    internal bool HasUncertainSubmission(ReviewTarget target)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT 1 FROM github_review_attempts WHERE account_id = $account AND repository = $repository COLLATE NOCASE
                AND pull_number = $pull AND uncertain = 1 AND expires_at > $now LIMIT 1
            """);
        BindPull(command, target);
        command.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeSeconds());
        return command.ExecuteScalar() is not null;
    }

    internal bool StartSubmission(long device, NotificationActionRequest request, ReviewTarget target, string generation)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            UPDATE github_review_attempts SET uncertain = 1
            WHERE device_id = $device AND request_id = $request AND outcome IS NULL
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
            """);
        BindTarget(command, device, request.NotificationId);
        BindPull(command, target);
        command.Parameters.AddWithValue("$request", request.RequestId);
        command.Parameters.AddWithValue("$generation", generation);
        return command.ExecuteNonQuery() == 1;
    }

    internal void Finish(long device, NotificationActionResult result, ReviewTarget target, bool keepUncertain)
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
        if (result.Outcome == NotificationActionOutcome.Succeeded)
        {
            using var resolve = connection.CreateCommand("""
                UPDATE github_review_attempts SET uncertain = 0, outcome = COALESCE(outcome, $success)
                WHERE account_id = $account AND repository = $repository COLLATE NOCASE
                    AND pull_number = $pull AND uncertain = 1
                """, transaction);
            BindPull(resolve, target);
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
