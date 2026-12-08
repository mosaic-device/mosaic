using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;

namespace Mosaic.Server.Integrations;

internal sealed record StoredIntegration(string AccountId, string AccountName, byte[] Credential, string Generation, long ConnectedAt, bool Rejected);

internal sealed class IntegrationStore(MosaicDatabase database)
{
    internal StoredIntegration? Read(string id)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            SELECT account_id, account_name, credential, generation, connected_at, rejected FROM integrations WHERE id = $id
            """);
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), (byte[])reader[2], reader.GetString(3),
            reader.GetInt64(4), reader.GetBoolean(5)) : null;
    }

    internal void Save(string id, StoredIntegration value)
    {
        using var connection = database.OpenConnection();
        Save(connection, null, id, value);
    }

    internal static void Save(SqliteConnection connection, SqliteTransaction? transaction, string id, StoredIntegration value)
    {
        using var command = connection.CreateCommand("""
            INSERT INTO integrations (id, account_id, account_name, credential, generation, connected_at, rejected)
            VALUES ($id, $account, $name, $credential, $generation, $connected, 0)
            ON CONFLICT(id) DO UPDATE SET account_id = excluded.account_id, account_name = excluded.account_name,
                credential = excluded.credential, generation = excluded.generation, connected_at = excluded.connected_at, rejected = 0
            """, transaction);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$account", value.AccountId);
        command.Parameters.AddWithValue("$name", value.AccountName);
        command.Parameters.AddWithValue("$credential", value.Credential);
        command.Parameters.AddWithValue("$generation", value.Generation);
        command.Parameters.AddWithValue("$connected", value.ConnectedAt);
        command.ExecuteNonQuery();
    }

    internal static void Delete(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var command = connection.CreateCommand("DELETE FROM integrations WHERE id = $id", transaction);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    internal bool Reject(string id, string generation)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand("""
            UPDATE integrations SET rejected = 1 WHERE id = $id AND generation = $generation AND rejected = 0
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$generation", generation);
        return command.ExecuteNonQuery() != 0;
    }
}

internal sealed class IntegrationCredentialProtection(IConfiguration configuration)
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[]? _key = ReadKey(configuration["Integrations:CredentialKey"]);

    internal bool IsConfigured => _key is not null;

    internal byte[] Encrypt(string id, string token)
    {
        var plaintext = Encoding.UTF8.GetBytes(token);
        try
        {
            var result = new byte[NonceSize + TagSize + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
            using var cipher = new AesGcm(_key!, TagSize);
            cipher.Encrypt(result.AsSpan(0, NonceSize), plaintext, result.AsSpan(NonceSize + TagSize),
                result.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(id));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal string? Decrypt(string id, byte[] credential)
    {
        if (_key is null || credential.Length <= NonceSize + TagSize)
        {
            return null;
        }
        var plaintext = new byte[credential.Length - NonceSize - TagSize];
        try
        {
            using var cipher = new AesGcm(_key, TagSize);
            cipher.Decrypt(credential.AsSpan(0, NonceSize), credential.AsSpan(NonceSize + TagSize),
                credential.AsSpan(NonceSize, TagSize), plaintext, Encoding.UTF8.GetBytes(id));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[]? ReadKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        Span<byte> bytes = stackalloc byte[32];
        if (!Convert.TryFromBase64String(value, bytes, out var written) || written != bytes.Length)
        {
            throw new InvalidOperationException("Integrations:CredentialKey must encode 32 bytes in base64.");
        }
        var key = bytes.ToArray();
        CryptographicOperations.ZeroMemory(bytes);
        return key;
    }
}
