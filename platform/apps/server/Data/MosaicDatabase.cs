using Microsoft.Data.Sqlite;

namespace Mosaic.Server.Data;

/// <summary>The server's SQLite database and its versioned schema migrations.</summary>
public sealed class MosaicDatabase
{
    public const string PathKey = "Database:Path";
    public const string DefaultPath = "data/mosaic.db";

    // Append new migrations; never edit or reorder one that has shipped.
    private static readonly Migration[] Migrations =
    [
        new(1, "initial_admin_and_settings", """
            CREATE TABLE admin (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                username TEXT NOT NULL,
                password_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            ) STRICT;

            CREATE TABLE settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            ) STRICT;
            """),
        new(2, "admin_sessions", """
            CREATE TABLE sessions (
                token_hash BLOB PRIMARY KEY,
                admin_id INTEGER NOT NULL REFERENCES admin (id) ON DELETE CASCADE,
                created_at TEXT NOT NULL,
                idle_expires_at TEXT NOT NULL,
                absolute_expires_at TEXT NOT NULL
            ) STRICT;
            """),
        new(3, "devices", """
            CREATE TABLE devices (
                id INTEGER PRIMARY KEY,
                secret_hash BLOB NOT NULL UNIQUE CHECK (length(secret_hash) = 32),
                paired_at TEXT NOT NULL,
                revoked_at TEXT
            ) STRICT;
            """),
        new(4, "pending_notifications", """
            CREATE TABLE pending_notifications (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                device_id INTEGER NOT NULL REFERENCES devices (id) ON DELETE CASCADE,
                notification_id TEXT NOT NULL,
                integration_key TEXT NOT NULL,
                expires_at INTEGER NOT NULL,
                payload BLOB,
                UNIQUE (device_id, notification_id)
            ) STRICT;

            CREATE INDEX pending_notifications_device_order ON pending_notifications (device_id, sequence)
                WHERE payload IS NOT NULL;
            CREATE INDEX pending_notifications_integration ON pending_notifications (integration_key)
                WHERE payload IS NOT NULL;
            CREATE INDEX pending_notifications_expiry ON pending_notifications (expires_at);

            CREATE TRIGGER drop_revoked_device_notifications
            AFTER UPDATE OF revoked_at ON devices
            WHEN NEW.revoked_at IS NOT NULL
            BEGIN
                DELETE FROM pending_notifications WHERE device_id = NEW.id;
            END;
            """),
        new(5, "integrations", """
            CREATE TABLE integrations (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL,
                account_name TEXT NOT NULL,
                credential BLOB NOT NULL,
                generation TEXT NOT NULL,
                connected_at INTEGER NOT NULL,
                rejected INTEGER NOT NULL CHECK (rejected IN (0, 1))
            ) STRICT;
            """),
        new(6, "github_activity", """
            CREATE TABLE github_poll_state (
                integration_id TEXT PRIMARY KEY REFERENCES integrations (id) ON DELETE CASCADE,
                last_scan INTEGER,
                next_poll INTEGER NOT NULL,
                interval INTEGER NOT NULL
            ) STRICT;

            CREATE TABLE github_activity (
                integration_id TEXT NOT NULL REFERENCES integrations (id) ON DELETE CASCADE,
                event_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                occurred_at INTEGER NOT NULL,
                repository TEXT NOT NULL,
                title TEXT NOT NULL,
                pull_number INTEGER,
                author TEXT,
                branch TEXT,
                PRIMARY KEY (integration_id, event_id)
            ) STRICT;

            CREATE INDEX github_activity_time ON github_activity (integration_id, occurred_at, event_id);
            """),
        new(7, "github_thread_state", """
            ALTER TABLE github_poll_state ADD COLUMN threads TEXT NOT NULL DEFAULT '[]';
            """),
        new(8, "github_notification_handoff", """
            ALTER TABLE github_activity ADD COLUMN handled INTEGER NOT NULL DEFAULT 0 CHECK (handled IN (0, 1));
            CREATE INDEX github_activity_unhandled
                ON github_activity (integration_id, occurred_at, event_id) WHERE handled = 0;

            CREATE TABLE github_review_notification_targets (
                notification_id TEXT NOT NULL,
                device_id INTEGER NOT NULL REFERENCES devices (id) ON DELETE CASCADE,
                integration_id TEXT NOT NULL REFERENCES integrations (id) ON DELETE CASCADE,
                account_id TEXT NOT NULL,
                repository TEXT NOT NULL,
                pull_number INTEGER NOT NULL,
                expires_at INTEGER NOT NULL,
                PRIMARY KEY (notification_id, device_id)
            ) STRICT;

            CREATE INDEX github_review_notification_targets_expiry ON github_review_notification_targets (expires_at);

            CREATE TRIGGER drop_revoked_device_review_targets
            AFTER UPDATE OF revoked_at ON devices
            WHEN NEW.revoked_at IS NOT NULL
            BEGIN
                DELETE FROM github_review_notification_targets WHERE device_id = NEW.id;
            END;
            """),
        new(9, "github_notification_recipients", """
            ALTER TABLE github_activity ADD COLUMN recipients_initialized INTEGER NOT NULL DEFAULT 0
                CHECK (recipients_initialized IN (0, 1));

            CREATE TABLE github_notification_recipients (
                integration_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                device_id INTEGER NOT NULL REFERENCES devices (id) ON DELETE CASCADE,
                PRIMARY KEY (integration_id, event_id, device_id),
                FOREIGN KEY (integration_id, event_id)
                    REFERENCES github_activity (integration_id, event_id) ON DELETE CASCADE
            ) STRICT;
            """),
        new(10, "github_review_attempts", """
            CREATE TABLE github_review_attempts (
                device_id INTEGER NOT NULL,
                request_id TEXT NOT NULL,
                notification_id TEXT NOT NULL,
                action_id TEXT NOT NULL,
                account_id TEXT NOT NULL,
                repository TEXT NOT NULL,
                pull_number INTEGER NOT NULL,
                expires_at INTEGER NOT NULL,
                outcome INTEGER,
                reason TEXT NOT NULL DEFAULT '',
                uncertain INTEGER NOT NULL DEFAULT 0 CHECK (uncertain IN (0, 1)),
                PRIMARY KEY (device_id, request_id)
            ) STRICT;

            CREATE INDEX github_review_attempts_expiry ON github_review_attempts (expires_at);
            CREATE INDEX github_review_attempts_uncertain
                ON github_review_attempts (account_id, repository COLLATE NOCASE, pull_number, expires_at)
                WHERE uncertain = 1;
            """),
        new(11, "github_review_submission_identity", """
            ALTER TABLE github_review_attempts ADD COLUMN submitted_at INTEGER;
            ALTER TABLE github_review_attempts ADD COLUMN prior_approval_id INTEGER;
            UPDATE github_review_attempts SET submitted_at = expires_at - 86400
                WHERE uncertain = 1;
            """),
    ];

    /// <summary>How long a statement waits for another connection's lock unless told otherwise.</summary>
    public static readonly TimeSpan DefaultBusyTimeout = TimeSpan.FromSeconds(5);

    /// <param name="path">The database file.</param>
    /// <param name="busyTimeout">
    /// How long a statement waits for another connection's lock before failing. Whole seconds,
    /// at least one; <see cref="DefaultBusyTimeout"/> when null.
    /// </param>
    public MosaicDatabase(string path, TimeSpan? busyTimeout = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        var seconds = (int)Math.Ceiling((busyTimeout ?? DefaultBusyTimeout).TotalSeconds);
        if (seconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(busyTimeout), "The busy timeout must be at least one second.");
        }

        BusyTimeout = TimeSpan.FromSeconds(seconds);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            // The provider retries a busy statement for this long, on top of SQLite's own wait
            // below. Without it the provider's 30-second default applies, whatever SQLite waits.
            DefaultTimeout = seconds,
        }.ToString();
    }

    public string Path { get; }

    /// <summary>How long a statement waits for another connection's lock before failing.</summary>
    public TimeSpan BusyTimeout { get; }

    public string ConnectionString { get; }

    public static int LatestVersion => Migrations[^1].Version;

    /// <summary>Resolves <see cref="PathKey"/> (relative paths against the content root).</summary>
    public static MosaicDatabase FromConfiguration(IConfiguration configuration, string contentRootPath)
    {
        var configured = configuration[PathKey];
        var path = string.IsNullOrWhiteSpace(configured) ? DefaultPath : configured;
        return new MosaicDatabase(System.IO.Path.GetFullPath(path, contentRootPath));
    }

    /// <summary>
    /// Opens a connection that waits about <see cref="BusyTimeout"/> for another connection's lock,
    /// then fails with <c>SQLITE_BUSY</c>. Two waits are set to the same budget. Microsoft.Data.Sqlite
    /// retries a busy statement until its command timeout, but not one whose commit is busy when the
    /// statement is reset, which is where an <c>UPDATE ... RETURNING</c> read with
    /// <c>ExecuteScalar</c> commits; SQLite's own busy handler covers that step. Once SQLite has
    /// waited the whole budget, the provider's has passed too, so it fails instead of retrying.
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout = {(int)BusyTimeout.TotalMilliseconds}";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>Applies each pending migration once, in its own transaction.</summary>
    /// <returns>The versions applied by this call; empty when the schema is current.</returns>
    public IReadOnlyList<int> Migrate()
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = OpenConnection();
        Execute(connection, null, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                applied_at TEXT NOT NULL
            ) STRICT;
            """);

        var applied = new List<int>();
        foreach (var migration in Migrations)
        {
            // BEGIN IMMEDIATE takes the write lock before checking, so concurrent starts cannot both apply it.
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE version = $version";
                check.Parameters.AddWithValue("$version", migration.Version);
                if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
                {
                    continue;
                }
            }

            Execute(connection, transaction, migration.Sql);
            using (var record = connection.CreateCommand())
            {
                record.Transaction = transaction;
                record.CommandText = """
                    INSERT INTO schema_migrations (version, name, applied_at)
                    VALUES ($version, $name, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
                    """;
                record.Parameters.AddWithValue("$version", migration.Version);
                record.Parameters.AddWithValue("$name", migration.Name);
                record.ExecuteNonQuery();
            }

            transaction.Commit();
            applied.Add(migration.Version);
        }

        return applied;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed record Migration(int Version, string Name, string Sql);
}
