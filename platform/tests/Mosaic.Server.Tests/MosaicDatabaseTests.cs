using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Mosaic.Server.Data;

namespace Mosaic.Server.Tests;

public sealed class MosaicDatabaseTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mosaic-tests", Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "nested", "mosaic.db");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void EmptyDatabaseReceivesInitialSchema()
    {
        var database = new MosaicDatabase(DatabasePath);

        var applied = database.Migrate();

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], applied);
        Assert.True(File.Exists(DatabasePath));
        using var connection = database.OpenConnection();
        Assert.Equal(
            ["admin", "devices", "github_activity", "github_notification_recipients", "github_poll_state", "github_review_attempts", "github_review_notification_targets", "integrations", "pending_notifications", "schema_migrations", "sessions", "settings", "sqlite_sequence"],
            Strings(connection, "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name"));
        Assert.Equal(
            ["id", "username", "password_hash", "created_at", "updated_at"],
            Strings(connection, "SELECT name FROM pragma_table_info('admin')"));
        Assert.Equal(
            ["key", "value", "updated_at"],
            Strings(connection, "SELECT name FROM pragma_table_info('settings')"));
        Assert.Equal(
            ["token_hash", "admin_id", "created_at", "idle_expires_at", "absolute_expires_at"],
            Strings(connection, "SELECT name FROM pragma_table_info('sessions')"));
        Assert.Equal(
            ["id", "secret_hash", "paired_at", "revoked_at"],
            Strings(connection, "SELECT name FROM pragma_table_info('devices')"));
        Assert.Equal(
            ["1:initial_admin_and_settings", "2:admin_sessions", "3:devices", "4:pending_notifications", "5:integrations", "6:github_activity", "7:github_thread_state", "8:github_notification_handoff", "9:github_notification_recipients", "10:github_review_attempts", "11:github_review_submission_identity"],
            Strings(connection, "SELECT version || ':' || name FROM schema_migrations ORDER BY version"));
    }

    [Fact]
    public void DeletingTheAdminDeletesItsSessions()
    {
        var database = new MosaicDatabase(DatabasePath);
        database.Migrate();
        using var connection = database.OpenConnection();
        Execute(connection, """
            INSERT INTO admin VALUES (1, 'admin', 'hash', 'now', 'now');
            INSERT INTO sessions VALUES (x'01', 1, 'now', 'later', 'later');
            DELETE FROM admin;
            """);

        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM sessions"));
    }

    [Fact]
    public void ReapplyingMigrationsIsANoOp()
    {
        var database = new MosaicDatabase(DatabasePath);
        database.Migrate();

        Assert.Empty(database.Migrate());
        Assert.Empty(new MosaicDatabase(DatabasePath).Migrate());

        using var connection = database.OpenConnection();
        Assert.Equal((long)MosaicDatabase.LatestVersion, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations"));
    }

    [Fact]
    public void SavedDataSurvivesReopeningAndMigratingAgain()
    {
        var first = new MosaicDatabase(DatabasePath);
        first.Migrate();
        using (var connection = first.OpenConnection())
        {
            Execute(connection, """
                INSERT INTO admin (id, username, password_hash, created_at, updated_at)
                VALUES (1, 'admin', 'stored-hash', '2026-10-18T00:00:00Z', '2026-10-18T00:00:00Z');
                INSERT INTO settings (key, value, updated_at) VALUES ('display.name', 'Kitchen', '2026-10-18T00:00:00Z');
                """);
        }

        var reopened = new MosaicDatabase(DatabasePath);
        Assert.Empty(reopened.Migrate());

        using var check = reopened.OpenConnection();
        Assert.Equal(["admin|stored-hash"], Strings(check, "SELECT username || '|' || password_hash FROM admin"));
        Assert.Equal(["Kitchen"], Strings(check, "SELECT value FROM settings WHERE key = 'display.name'"));
    }

    [Fact]
    public void DevicesStoreOnlyA32ByteSecretHashOncePerCredential()
    {
        var database = new MosaicDatabase(DatabasePath);
        database.Migrate();
        using var connection = database.OpenConnection();
        var hash = "x'" + new string('a', 64) + "'";
        Execute(connection, $"INSERT INTO devices (secret_hash, paired_at) VALUES ({hash}, 'now')");

        var duplicate = Assert.Throws<SqliteException>(() =>
            Execute(connection, $"INSERT INTO devices (secret_hash, paired_at) VALUES ({hash}, 'now')"));
        var plainSecret = Assert.Throws<SqliteException>(() =>
            Execute(connection, "INSERT INTO devices (secret_hash, paired_at) VALUES (x'01', 'now')"));

        Assert.Equal(19, duplicate.SqliteErrorCode); // SQLITE_CONSTRAINT
        Assert.Equal(19, plainSecret.SqliteErrorCode);
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM devices"));
    }

    [Fact]
    public void AdminTableHoldsASingleAdmin()
    {
        var database = new MosaicDatabase(DatabasePath);
        database.Migrate();
        using var connection = database.OpenConnection();
        Execute(connection, "INSERT INTO admin VALUES (1, 'admin', 'hash', 'now', 'now')");

        var error = Assert.Throws<SqliteException>(() =>
            Execute(connection, "INSERT INTO admin VALUES (2, 'second', 'hash', 'now', 'now')"));

        Assert.Equal(19, error.SqliteErrorCode); // SQLITE_CONSTRAINT
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM admin"));
    }

    [Fact]
    public void PathComesFromConfigurationRelativeToContentRoot()
    {
        var empty = new ConfigurationBuilder().Build();
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MosaicDatabase.PathKey] = "state/custom.db" })
            .Build();

        Assert.Equal(
            Path.Combine(_directory, "data", "mosaic.db"),
            MosaicDatabase.FromConfiguration(empty, _directory).Path);
        Assert.Equal(
            Path.Combine(_directory, "state", "custom.db"),
            MosaicDatabase.FromConfiguration(configured, _directory).Path);
    }

    [Fact]
    public async Task AWriteWaitsForAReaderInsteadOfFailing()
    {
        var database = new MosaicDatabase(DatabasePath);
        database.Migrate();
        var devices = new Mosaic.Server.Devices.DeviceStore(database, TimeProvider.System);
        var id = devices.Pair(new byte[32])!.Id;

        // A reader holds its lock while the removal commits, as another request's query would.
        using var reader = database.OpenConnection();
        using var transaction = reader.BeginTransaction(deferred: true);
        Scalar(reader, "SELECT COUNT(*) FROM devices", transaction);
        var revoke = Task.Run(() => devices.Revoke(id), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(revoke.IsCompleted);
        transaction.Commit();

        Assert.Equal(new byte[32], await revoke);
    }

    [Fact]
    public void AWriteBlockedByAnotherWriterFailsWithinTheBusyTimeout()
    {
        var database = new MosaicDatabase(DatabasePath, TimeSpan.FromSeconds(1));
        database.Migrate();
        var devices = new Mosaic.Server.Devices.DeviceStore(database, TimeProvider.System);

        // Another connection holds the write lock, as a backup or a long transaction would.
        using var holder = database.OpenConnection();
        var transaction = holder.BeginTransaction(deferred: false);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        var busy = Assert.Throws<SqliteException>(() => devices.Pair(new byte[32]));

        // Without the provider's own timeout set, this took over 30 seconds.
        Assert.Equal(5, busy.SqliteErrorCode);
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(0.8), TimeSpan.FromSeconds(4));
        transaction.Rollback();
        transaction.Dispose();

        using var connection = database.OpenConnection();
        Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM devices"));
        Assert.NotNull(devices.Pair(new byte[32]));
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM devices"));
    }

    [Fact]
    public void TheBusyTimeoutIsWholeSecondsOfAtLeastOne()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), new MosaicDatabase(DatabasePath).BusyTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), new MosaicDatabase(DatabasePath, TimeSpan.FromMilliseconds(1500)).BusyTimeout);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MosaicDatabase(DatabasePath, TimeSpan.Zero));
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command.ExecuteScalar();
    }

    private static List<string> Strings(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
