using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Docent.Core;
using Docent.Remote;
using Docent.Storage;

namespace Docent.Server;

/// <summary>A key as the server knows it. The key itself is shown once, when it is issued.</summary>
internal sealed record KeyRow(string Id, string Namespace, KeyAccess Access, string? Label, DateTimeOffset CreatedAt);

/// <summary>The keys of the namespaces, beside the instance's own tables. Only a hash of each is kept.</summary>
internal sealed class KeyStore(SqlDialect dialect) : SqlStore(dialect)
{
    private const string Mark = "dk_";
    private readonly string _table = dialect.Prefix + "server_keys", _written = dialect.Prefix + "server_written";

    public Task PrepareAsync(CancellationToken ct) => Once($"""
        CREATE TABLE IF NOT EXISTS {_table} (
            id TEXT PRIMARY KEY, hash TEXT NOT NULL UNIQUE, namespace TEXT NOT NULL, access TEXT NOT NULL, label TEXT, created_at BIGINT NOT NULL);
        CREATE TABLE IF NOT EXISTS {_written} (id INTEGER PRIMARY KEY, at BIGINT NOT NULL)
        """, [], ct);

    /// <summary>Issues a key. This is the only time it can be seen.</summary>
    public async Task<(KeyRow Row, string Key)> IssueAsync(string ns, KeyAccess access, string? label, CancellationToken ct)
    {
        // Made of 256 random bits, so a plain hash is as good as a slow one: there is nothing to guess.
        var key = Mark + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var row = new KeyRow(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), ns, access, label, DateTimeOffset.UtcNow);
        await Once($"INSERT INTO {_table} (id, hash, namespace, access, label, created_at) VALUES (@id, @hash, @ns, @access, @label, @created)",
            [("id", row.Id), ("hash", Hash(key)), ("ns", ns), ("access", access.ToString()), ("label", label), ("created", row.CreatedAt.ToUnixTimeMilliseconds())], ct).ConfigureAwait(false);
        return (row, key);
    }

    public async Task<KeyRow?> FindAsync(string key, CancellationToken ct) =>
        key.StartsWith(Mark, StringComparison.Ordinal) ? (await SelectAsync("WHERE hash = @hash", [("hash", Hash(key))], ct).ConfigureAwait(false)).SingleOrDefault() : null;

    public Task<IReadOnlyList<KeyRow>> ListAsync(string? ns, CancellationToken ct) => SelectAsync(ns is null ? "" : "WHERE namespace = @ns", ns is null ? [] : [("ns", ns)], ct);

    public async Task<bool> RevokeAsync(string id, CancellationToken ct) => await Once($"DELETE FROM {_table} WHERE id = @id", [("id", id)], ct).ConfigureAwait(false) == 1;

    /// <summary>Fails when the store cannot be reached.</summary>
    public Task ReachAsync(CancellationToken ct) => Scalar($"SELECT COUNT(*) FROM {_table} WHERE id = ''", [], ct);

    /// <summary>Fails when the store takes nothing, as with a full disk. It writes a line of its own, over the last one.</summary>
    public Task WriteAsync(CancellationToken ct) =>
        Once($"INSERT INTO {_written} (id, at) VALUES (1, @now) ON CONFLICT (id) DO UPDATE SET at = excluded.at", [("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())], ct);

    /// <summary>Whether two keys are the same, in a time that does not tell how much of them is.</summary>
    public static bool AreSame(string one, string other) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(one)), SHA256.HashData(Encoding.UTF8.GetBytes(other)));

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private Task<IReadOnlyList<KeyRow>> SelectAsync(string where, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard<IReadOnlyList<KeyRow>>(async () =>
    {
        var rows = new List<KeyRow>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT id, namespace, access, label, created_at FROM {_table} {where} ORDER BY namespace, created_at, id", values, ct).ConfigureAwait(false))
            rows.Add(new KeyRow(row.GetString(0), row.GetString(1), Enum.Parse<KeyAccess>(row.GetString(2)), row.IsDBNull(3) ? null : row.GetString(3), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(4))));
        return rows;
    });
}
