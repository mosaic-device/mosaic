using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;

namespace Mosaic.Server.Integrations;

internal sealed record GitHubActivity(string Id, string Kind, long OccurredAt, string Repository, string Title,
    int? PullNumber = null, string? Author = null, string? Branch = null);
internal sealed record GitHubPollState(long? LastScan, long NextPoll, int Interval)
{
    internal GitHubThread[] Threads { get; init; } = [];
}

internal sealed record GitHubThread(string Id, long UpdatedAt, string Reason, string Repository,
    int? PullNumber, string? Workflow, string? Branch, long? NextAttempt, int Attempts);

[JsonSerializable(typeof(GitHubThread[]))]
internal sealed partial class GitHubThreadJson : JsonSerializerContext { }

internal sealed class GitHubActivityStore(MosaicDatabase database)
{
    private const string IntegrationId = "github";

    internal GitHubPollState Read()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT last_scan, next_poll, interval, threads FROM github_poll_state WHERE integration_id = $id
            """);
        command.Parameters.AddWithValue("$id", IntegrationId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2))
            {
                Threads = JsonSerializer.Deserialize(reader.GetString(3), GitHubThreadJson.Default.GitHubThreadArray) ?? [],
            }
            : new(null, 0, 60);
    }

    internal bool Save(string generation, GitHubPollState state, IReadOnlyList<GitHubActivity> activities)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var current = connection.CreateCommand("""
            SELECT 1 FROM integrations WHERE id = $id AND generation = $generation AND rejected = 0
            """, transaction);
        current.Parameters.AddWithValue("$id", IntegrationId);
        current.Parameters.AddWithValue("$generation", generation);
        if (current.ExecuteScalar() is null)
        {
            return false;
        }

        using var checkpoint = connection.CreateCommand("""
            INSERT INTO github_poll_state (integration_id, last_scan, next_poll, interval, threads)
            VALUES ($id, $scan, $next, $interval, $threads)
            ON CONFLICT(integration_id) DO UPDATE SET
                last_scan = excluded.last_scan, next_poll = excluded.next_poll, interval = excluded.interval,
                threads = excluded.threads
            """, transaction);
        checkpoint.Parameters.AddWithValue("$id", IntegrationId);
        checkpoint.Parameters.AddWithValue("$scan", (object?)state.LastScan ?? DBNull.Value);
        checkpoint.Parameters.AddWithValue("$next", state.NextPoll);
        checkpoint.Parameters.AddWithValue("$interval", state.Interval);
        checkpoint.Parameters.AddWithValue("$threads", JsonSerializer.Serialize(state.Threads, GitHubThreadJson.Default.GitHubThreadArray));
        checkpoint.ExecuteNonQuery();

        using var insert = connection.CreateCommand("""
            INSERT INTO github_activity
                (integration_id, event_id, kind, occurred_at, repository, title, pull_number, author, branch)
            VALUES ($id, $event, $kind, $time, $repository, $title, $pull, $author, $branch)
            ON CONFLICT(integration_id, event_id) DO NOTHING
            """, transaction);
        insert.Parameters.AddWithValue("$id", IntegrationId);
        var eventId = insert.Parameters.Add("$event", SqliteType.Text);
        var kind = insert.Parameters.Add("$kind", SqliteType.Text);
        var occurred = insert.Parameters.Add("$time", SqliteType.Integer);
        var repo = insert.Parameters.Add("$repository", SqliteType.Text);
        var title = insert.Parameters.Add("$title", SqliteType.Text);
        var pull = insert.Parameters.Add("$pull", SqliteType.Integer);
        var author = insert.Parameters.Add("$author", SqliteType.Text);
        var branch = insert.Parameters.Add("$branch", SqliteType.Text);
        foreach (var activity in activities)
        {
            eventId.Value = activity.Id;
            kind.Value = activity.Kind;
            occurred.Value = activity.OccurredAt;
            repo.Value = activity.Repository;
            title.Value = activity.Title;
            pull.Value = (object?)activity.PullNumber ?? DBNull.Value;
            author.Value = (object?)activity.Author ?? DBNull.Value;
            branch.Value = (object?)activity.Branch ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }

        using var expire = connection.CreateCommand("""
            DELETE FROM github_activity WHERE integration_id = $id AND occurred_at < $cutoff
            """, transaction);
        expire.Parameters.AddWithValue("$id", IntegrationId);
        // Keep a margin beyond the eligibility window for retries and modest clock adjustments.
        expire.Parameters.AddWithValue("$cutoff", (object?)(state.LastScan - 24 * 60 * 60) ?? long.MinValue);
        expire.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    // #190 consumes these records without needing to understand GitHub's notification threads.
    internal IReadOnlyList<GitHubActivity> ReadActivity()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT event_id, kind, occurred_at, repository, title, pull_number, author, branch
            FROM github_activity WHERE integration_id = $id ORDER BY occurred_at, event_id
            """);
        command.Parameters.AddWithValue("$id", IntegrationId);
        using var reader = command.ExecuteReader();
        var result = new List<GitHubActivity>();
        while (reader.Read())
        {
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return result;
    }
}
