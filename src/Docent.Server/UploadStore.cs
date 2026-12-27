using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Docent.Storage;

namespace Docent.Server;

/// <summary>Where an uploaded file is on its way into the collection.</summary>
internal enum UploadState
{
    /// <summary>It waits for its turn.</summary>
    Queued,

    /// <summary>Its text is being taken out.</summary>
    Reading,

    /// <summary>Its text is stored and on its way into the index. The file itself is gone.</summary>
    Indexing,

    /// <summary>It is done, whatever came of it.</summary>
    Done,
}

/// <summary>An uploaded file, without its content.</summary>
/// <param name="Id">Rises with the order of arrival.</param>
/// <param name="CollectionUid">The collection it goes into.</param>
/// <param name="Namespace">The namespace of that collection.</param>
/// <param name="Name">The document's name.</param>
/// <param name="Attributes">The document's attributes, normalized.</param>
/// <param name="State">How far it is.</param>
/// <param name="Attempts">How often reading it was begun and not ended by the server itself.</param>
/// <param name="ReceivedAt">When it arrived.</param>
/// <param name="Result">What came of it, once it is done: the answer as JSON.</param>
internal sealed record UploadRow(string Id, string CollectionUid, string Namespace, string Name, string Attributes, UploadState State, int Attempts, DateTimeOffset ReceivedAt, string? Result);

/// <summary>What waits in a line.</summary>
internal sealed record LineFacts(long Waiting, long Working, DateTimeOffset? OldestReceivedAt);

/// <summary>
/// The files that were accepted and are not done yet, beside the instance's own tables. An accepted file is in here before
/// its sender hears so, and its content leaves as soon as its text is stored.
/// </summary>
internal sealed class UploadStore(SqlDialect dialect) : SqlStore(dialect)
{
    private const string Columns = "id, collection_uid, namespace, name, attributes, state, attempts, received_at, result";
    private readonly string _table = dialect.Prefix + "server_uploads", _contents = dialect.Prefix + "server_upload_contents";

    public async Task PrepareAsync(CancellationToken ct)
    {
        await Once($"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id TEXT PRIMARY KEY, collection_uid TEXT NOT NULL, namespace TEXT NOT NULL, name TEXT NOT NULL, attributes TEXT NOT NULL,
                state TEXT NOT NULL, attempts INTEGER NOT NULL, received_at BIGINT NOT NULL, finished_at BIGINT, result TEXT);
            CREATE INDEX IF NOT EXISTS server_uploads_open ON {_table} (namespace, id) WHERE state <> '{UploadState.Done}';
            CREATE INDEX IF NOT EXISTS server_uploads_name ON {_table} (collection_uid, name);
            CREATE TABLE IF NOT EXISTS {_contents} (id TEXT PRIMARY KEY, content {Dialect.Bytes} NOT NULL)
            """, [], ct).ConfigureAwait(false);

        // A server that was killed may have had no time for it.
        Dialect.Forget();
    }

    public async Task<string> AddAsync(string uid, string ns, string name, string attributes, byte[] content, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var id = now.UtcTicks.ToString("x16", CultureInfo.InvariantCulture) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return await Guard(async () =>
        {
            await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"INSERT INTO {_contents} (id, content) VALUES (@id, @content)", [("id", id), ("content", content)], ct, transaction).ConfigureAwait(false);
            await ExecuteAsync(connection, $"""
                INSERT INTO {_table} (id, collection_uid, namespace, name, attributes, state, attempts, received_at)
                VALUES (@id, @uid, @ns, @name, @attributes, '{UploadState.Queued}', 0, @now)
                """, [("id", id), ("uid", uid), ("ns", ns), ("name", name), ("attributes", attributes), ("now", now.ToUnixTimeMilliseconds())], ct, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return id;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The first file in each namespace's line, leaving out those that were begun too often. Files of one name go one after
    /// the other, so what lies behind one that is not done waits.
    /// </summary>
    public Task<IReadOnlyList<UploadRow>> ListNextAsync(int attempts, CancellationToken ct) => SelectAsync($"""
        WHERE id IN (SELECT MIN(u.id) FROM {_table} u WHERE u.state = '{UploadState.Queued}' AND u.attempts < @attempts
            AND NOT EXISTS (SELECT 1 FROM {_table} o WHERE o.collection_uid = u.collection_uid AND o.name = u.name AND o.id < u.id AND o.state <> '{UploadState.Done}')
            GROUP BY u.namespace)
        """, [("attempts", attempts)], ct);

    /// <summary>Begins to read a file; null when it was taken back meanwhile.</summary>
    public Task<byte[]?> BeginAsync(string id, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        if (await ExecuteAsync(connection, $"UPDATE {_table} SET state = '{UploadState.Reading}', attempts = attempts + 1 WHERE id = @id AND state = '{UploadState.Queued}'", [("id", id)], ct).ConfigureAwait(false) == 0) return null;
        byte[]? content = null;
        await foreach (var row in QueryAsync(connection, $"SELECT content FROM {_contents} WHERE id = @id", [("id", id)], ct).ConfigureAwait(false)) content = row.GetFieldValue<byte[]>(0);
        return content;
    });

    /// <summary>Puts a file back in line that the server has let go of itself. Only what a stop interrupts counts as an attempt.</summary>
    public Task RequeueAsync(string id, CancellationToken ct) =>
        Once($"UPDATE {_table} SET state = '{UploadState.Queued}', attempts = attempts - 1 WHERE id = @id AND state = '{UploadState.Reading}'", [("id", id)], ct);

    /// <summary>Notes that a file's text is stored, and drops the file.</summary>
    public Task StoredAsync(string id, CancellationToken ct) => MoveAsync(id, $"state = '{UploadState.Indexing}'", [], ct);

    public Task FinishAsync(string id, string? result, CancellationToken ct) =>
        MoveAsync(id, $"state = '{UploadState.Done}', finished_at = @now, result = @result", [("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("result", result)], ct);

    public async Task<UploadRow?> FindAsync(string uid, string id, CancellationToken ct) => (await SelectAsync("WHERE collection_uid = @uid AND id = @id", [("uid", uid), ("id", id)], ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>The files of a collection that are not done, in the order of arrival.</summary>
    public Task<IReadOnlyList<UploadRow>> ListOpenAsync(string uid, CancellationToken ct) => SelectAsync($"WHERE collection_uid = @uid AND state <> '{UploadState.Done}'", [("uid", uid)], ct);

    /// <summary>How many files of the namespace, or of all, wait and are worked on.</summary>
    public Task<LineFacts> LineAsync(string? ns, CancellationToken ct) => Guard(async () =>
    {
        var line = new LineFacts(0, 0, null);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT COALESCE(SUM(CASE WHEN state = '{UploadState.Queued}' THEN 1 ELSE 0 END), 0), COALESCE(SUM(CASE WHEN state <> '{UploadState.Queued}' THEN 1 ELSE 0 END), 0),
                   MIN(CASE WHEN state = '{UploadState.Queued}' THEN received_at END)
            FROM {_table} WHERE state <> '{UploadState.Done}'{(ns is null ? "" : " AND namespace = @ns")}
            """, ns is null ? [] : [("ns", ns)], ct).ConfigureAwait(false))
            line = new LineFacts(row.GetInt64(0), row.GetInt64(1), row.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(2)));
        return line;
    });

    /// <summary>How many files of the namespace, or of one collection, were accepted and are not read yet.</summary>
    public async Task<long> CountUnreadAsync(string ns, string? uid, CancellationToken ct) => await Scalar(
        $"SELECT COUNT(*) FROM {_table} WHERE namespace = @ns AND state IN ('{UploadState.Queued}', '{UploadState.Reading}'){(uid is null ? "" : " AND collection_uid = @uid")}",
        uid is null ? [("ns", ns)] : [("ns", ns), ("uid", uid)], ct).ConfigureAwait(false) ?? 0;

    /// <summary>How many files of the namespace arrived before this one and are not done.</summary>
    public async Task<long> CountAheadAsync(string ns, string id, CancellationToken ct) =>
        await Scalar($"SELECT COUNT(*) FROM {_table} WHERE namespace = @ns AND id < @id AND state <> '{UploadState.Done}'", [("ns", ns), ("id", id)], ct).ConfigureAwait(false) ?? 0;

    /// <summary>Takes back the files of one name, or of the whole collection. True when any of them was still open.</summary>
    public Task<bool> RemoveAsync(string uid, string? name, CancellationToken ct) => Guard(async () =>
    {
        (string, object?)[] values = name is null ? [("uid", uid)] : [("uid", uid), ("name", name)];
        var those = $"collection_uid = @uid{(name is null ? "" : " AND name = @name")}";
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_contents} WHERE id IN (SELECT id FROM {_table} WHERE {those})", values, ct, transaction).ConfigureAwait(false);
        var open = await ExecuteAsync(connection, $"DELETE FROM {_table} WHERE {those} AND state <> '{UploadState.Done}'", values, ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_table} WHERE {those}", values, ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        Dialect.Forget();
        return open > 0;
    });

    /// <summary>Puts back in line what was being read when the server stopped, and gives what was already stored then.</summary>
    public async Task<IReadOnlyList<UploadRow>> ResumeAsync(CancellationToken ct)
    {
        await Once($"UPDATE {_table} SET state = '{UploadState.Queued}' WHERE state = '{UploadState.Reading}'", [], ct).ConfigureAwait(false);
        return await SelectAsync($"WHERE state = '{UploadState.Indexing}'", [], ct).ConfigureAwait(false);
    }

    /// <summary>Forgets the results nobody asked for in time and, when no file is left, gives back the space the files took.</summary>
    public async Task TidyAsync(DateTimeOffset before, CancellationToken ct)
    {
        await Once($"DELETE FROM {_table} WHERE state = '{UploadState.Done}' AND finished_at < @before", [("before", before.ToUnixTimeMilliseconds())], ct).ConfigureAwait(false);
        await Guard(async () =>
        {
            await Dialect.ReclaimAsync(_contents, ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    private Task MoveAsync(string id, string change, (string, object?)[] values, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, $"UPDATE {_table} SET {change} WHERE id = @id", [("id", id), .. values], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_contents} WHERE id = @id", [("id", id)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        Dialect.Forget();
        return true;
    });

    private Task<IReadOnlyList<UploadRow>> SelectAsync(string where, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard<IReadOnlyList<UploadRow>>(async () =>
    {
        var rows = new List<UploadRow>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT {Columns} FROM {_table} {where} ORDER BY id", values, ct).ConfigureAwait(false)) rows.Add(Read(row));
        return rows;
    });

    private static UploadRow Read(DbDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), Enum.Parse<UploadState>(row.GetString(5)),
        row.GetInt32(6), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(7)), row.IsDBNull(8) ? null : row.GetString(8));
}
