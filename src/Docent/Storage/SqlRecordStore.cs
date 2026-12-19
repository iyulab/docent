using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Docent.Core;

namespace Docent.Storage;

/// <summary>The source of truth in a SQL database.</summary>
internal sealed class SqlRecordStore(SqlDialect dialect) : IRecordStore
{
    private readonly string _p = dialect.Prefix;

    public string Location => dialect.Location;

    public string Kind => dialect.Kind;

    public ValueTask DisposeAsync() => dialect.DisposeAsync();

    public Task<InstanceFacts?> ReadFactsAsync(CancellationToken ct) => Guard<InstanceFacts?>(async () =>
    {
        if (!await dialect.ExistsAsync(ct).ConfigureAwait(false)) return null;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT name, value FROM {_p}instance", [], ct).ConfigureAwait(false))
            facts[row.GetString(0)] = row.GetString(1);
        if (facts.Count == 0) return null;
        int Number(string name) => int.Parse(facts[name], CultureInfo.InvariantCulture);
        if (Number("format") > InstanceFacts.CurrentFormat)
            throw DocentException.Conflicting("instance_format_too_new", $"The instance at {Location} has storage format {facts["format"]}; this version of docent reads up to {InstanceFacts.CurrentFormat}. Use the version that created it, or a later one.", "format");
        return new InstanceFacts(Number("format"), facts["state"],
            new EmbeddingSpace(facts["embedding_provider"], facts["embedding_model"], Number("embedding_dimensions"), facts["embedding_revision"]),
            new InstanceLimits(Number("max_text_length"), Number("max_batch_size"), Number("max_results"), Number("max_query_length")));
    });

    public Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct) => Guard(() => dialect.LockCreationAsync(ct));

    public Task WriteFactsAsync(InstanceFacts facts, CancellationToken ct) => Guard(async () =>
    {
        await dialect.PrepareAsync(ct).ConfigureAwait(false);
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, $"""
            CREATE TABLE IF NOT EXISTS {_p}instance (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS {_p}collections (
                uid TEXT PRIMARY KEY, namespace TEXT NOT NULL, name TEXT NOT NULL, description TEXT, attributes TEXT NOT NULL,
                created_at BIGINT NOT NULL, UNIQUE (namespace, name));
            CREATE TABLE IF NOT EXISTS {_p}records (
                collection_uid TEXT NOT NULL REFERENCES {_p}collections (uid), id TEXT NOT NULL, text TEXT NOT NULL,
                attributes TEXT NOT NULL, anchor TEXT, hash TEXT NOT NULL, version BIGINT NOT NULL, indexed_version BIGINT NOT NULL,
                created_at BIGINT NOT NULL, updated_at BIGINT NOT NULL, lease_owner TEXT, lease_until DOUBLE PRECISION,
                PRIMARY KEY (collection_uid, id));
            CREATE INDEX IF NOT EXISTS records_lagging ON {_p}records (collection_uid, id) WHERE indexed_version <> version;
            CREATE TABLE IF NOT EXISTS {_p}purges (collection_uid TEXT PRIMARY KEY);
            """, [], ct, transaction).ConfigureAwait(false);
        foreach (var (name, value) in new (string, object)[]
                 {
                     ("format", facts.Format), ("state", facts.State),
                     ("embedding_provider", facts.Space.Provider), ("embedding_model", facts.Space.Model),
                     ("embedding_dimensions", facts.Space.Dimensions), ("embedding_revision", facts.Space.Revision),
                     ("max_text_length", facts.Limits.MaxTextLength), ("max_batch_size", facts.Limits.MaxBatchSize),
                     ("max_results", facts.Limits.MaxResults), ("max_query_length", facts.Limits.MaxQueryLength),
                 })
        {
            await ExecuteAsync(connection, $"INSERT INTO {_p}instance (name, value) VALUES (@name, @value) ON CONFLICT (name) DO UPDATE SET value = excluded.value",
                [("name", name), ("value", Convert.ToString(value, CultureInfo.InvariantCulture))], ct, transaction).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    });

    public Task<(CollectionRow Row, bool Created)> EnsureCollectionAsync(CollectionRow wanted, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        var created = await ExecuteAsync(connection, $"""
            INSERT INTO {_p}collections (uid, namespace, name, description, attributes, created_at)
            VALUES (@uid, @ns, @name, @description, @attributes, @created) ON CONFLICT (namespace, name) DO NOTHING
            """,
            [("uid", wanted.Uid), ("ns", wanted.Namespace), ("name", wanted.Name), ("description", wanted.Description), ("attributes", Write(wanted.Attributes)), ("created", wanted.CreatedAt.ToUnixTimeMilliseconds())], ct).ConfigureAwait(false) == 1;
        var row = await FindAsync(connection, wanted.Namespace, wanted.Name, ct).ConfigureAwait(false)
            ?? throw DocentException.NotAvailable("collection_changed", $"The collection '{wanted.Name}' was deleted while it was being declared. Declare it again.", subject: wanted.Name);
        if (!created && wanted.Description is not null && wanted.Description != row.Description && row.Attributes.ToHashSet().SetEquals(wanted.Attributes))
        {
            await ExecuteAsync(connection, $"UPDATE {_p}collections SET description = @description WHERE uid = @uid",
                [("description", wanted.Description), ("uid", row.Uid)], ct).ConfigureAwait(false);
            row = row with { Description = wanted.Description };
        }

        return (row, created);
    });

    public Task<CollectionRow?> FindCollectionAsync(string ns, string name, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        return await FindAsync(connection, ns, name, ct).ConfigureAwait(false);
    });

    public Task<IReadOnlyList<CollectionRow>> ListCollectionsAsync(string? ns, CancellationToken ct) => Guard<IReadOnlyList<CollectionRow>>(async () =>
    {
        var rows = new List<CollectionRow>();
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"{SelectCollections}{(ns is null ? "" : " WHERE c.namespace = @ns")} ORDER BY c.namespace, c.name",
                           ns is null ? [] : [("ns", ns)], ct).ConfigureAwait(false))
            rows.Add(ReadCollection(row));
        return rows;
    });

    public Task<bool> DeleteCollectionAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Taking the collection's row first makes writers finish before, or find it gone after.
        if (await ExecuteAsync(connection, $"UPDATE {_p}collections SET name = name WHERE uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false) == 0) return false;
        await ExecuteAsync(connection, $"INSERT INTO {_p}purges (collection_uid) VALUES (@uid) ON CONFLICT DO NOTHING", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_p}records WHERE collection_uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_p}collections WHERE uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    });

    public Task<IReadOnlyList<string>> ListPurgesAsync(CancellationToken ct) => Guard<IReadOnlyList<string>>(async () =>
    {
        var uids = new List<string>();
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT collection_uid FROM {_p}purges", [], ct).ConfigureAwait(false)) uids.Add(row.GetString(0));
        return uids;
    });

    public Task CompletePurgeAsync(string uid, CancellationToken ct) =>
        Once($"DELETE FROM {_p}purges WHERE collection_uid = @uid", [("uid", uid)], ct);

    public Task<IReadOnlyList<WrittenRecord>?> WriteAsync(string uid, IReadOnlyList<RecordDraft> drafts, CancellationToken ct) => Guard<IReadOnlyList<WrittenRecord>?>(async () =>
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var written = new Dictionary<string, WrittenRecord>(StringComparer.Ordinal);
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var alive = false;
        await foreach (var _ in QueryAsync(connection, $"SELECT uid FROM {_p}collections WHERE uid = @uid {dialect.ShareLock}", [("uid", uid)], ct, transaction).ConfigureAwait(false)) alive = true;
        if (!alive) return null;

        // One order for every writer, so that two batches never wait for each other.
        foreach (var draft in drafts.OrderBy(d => d.Id, StringComparer.Ordinal))
        {
            await foreach (var row in QueryAsync(connection, $"""
                INSERT INTO {_p}records AS r (collection_uid, id, text, attributes, anchor, hash, version, indexed_version, created_at, updated_at)
                VALUES (@uid, @id, @text, @attributes, @anchor, @hash, 1, 0, @now, @now)
                ON CONFLICT (collection_uid, id) DO UPDATE
                SET text = excluded.text, attributes = excluded.attributes, anchor = excluded.anchor, hash = excluded.hash,
                    version = r.version + 1, updated_at = excluded.updated_at
                WHERE r.hash <> excluded.hash
                RETURNING version, indexed_version
                """,
                [("uid", uid), ("id", draft.Id), ("text", draft.Text), ("attributes", draft.Attributes), ("anchor", draft.Anchor), ("hash", draft.Hash), ("now", now)], ct, transaction).ConfigureAwait(false))
            {
                written[draft.Id] = new WrittenRecord(draft.Id, row.GetInt64(0), row.GetInt64(0) == 1 ? PutOutcome.Created : PutOutcome.Replaced, row.GetInt64(1));
            }

            if (written.ContainsKey(draft.Id)) continue;
            await foreach (var row in QueryAsync(connection, $"SELECT version, indexed_version FROM {_p}records WHERE collection_uid = @uid AND id = @id", [("uid", uid), ("id", draft.Id)], ct, transaction).ConfigureAwait(false))
                written[draft.Id] = new WrittenRecord(draft.Id, row.GetInt64(0), PutOutcome.Unchanged, row.GetInt64(1));
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return [.. drafts.Select(d => written[d.Id])];
    });

    public Task<IReadOnlyList<RecordRow>> ReadAsync(string uid, IReadOnlyCollection<string> ids, CancellationToken ct) => Guard<IReadOnlyList<RecordRow>>(async () =>
    {
        var rows = new List<RecordRow>(ids.Count);
        if (ids.Count == 0) return rows;
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT id, text, attributes, anchor, version, indexed_version, created_at, updated_at
            FROM {_p}records WHERE collection_uid = @uid AND id IN {dialect.Strings("@ids")}
            """, [("uid", uid), ("ids", Json(ids))], ct).ConfigureAwait(false))
        {
            rows.Add(new RecordRow(row.GetString(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), row.GetInt64(4), row.GetInt64(5),
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6)), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(7))));
        }

        return rows;
    });

    public async Task<bool> MarkNotIndexedAsync(RecordKey key, CancellationToken ct) =>
        await Once($"UPDATE {_p}records SET indexed_version = 0 WHERE collection_uid = @uid AND id = @id", [("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 1;

    public async Task<bool?> LeaseForDeletionAsync(RecordKey key, string owner, TimeSpan duration, CancellationToken ct)
    {
        if (await Once($"""
            UPDATE {_p}records SET indexed_version = 0, lease_owner = @owner, lease_until = {dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id = @id AND (lease_owner IS NULL OR lease_until < {dialect.Now})
            """, [("owner", owner), ("seconds", duration.TotalSeconds), ("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 1) return true;
        return (await ReadAsync(key.CollectionUid, [key.Id], ct).ConfigureAwait(false)).Count == 0 ? null : false;
    }

    public async Task<bool> DeleteLeasedAsync(RecordKey key, string owner, CancellationToken ct) =>
        await Once($"DELETE FROM {_p}records WHERE collection_uid = @uid AND id = @id AND lease_owner = @owner", [("uid", key.CollectionUid), ("id", key.Id), ("owner", owner)], ct).ConfigureAwait(false) == 1;

    public Task<IReadOnlyList<LeasedRecord>> LeaseAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct) => Guard<IReadOnlyList<LeasedRecord>>(async () =>
    {
        var leased = new List<LeasedRecord>();
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            UPDATE {_p}records SET lease_owner = @owner, lease_until = {dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id IN (
                SELECT id FROM {_p}records
                WHERE collection_uid = @uid AND id IN {dialect.Strings("@ids")} AND indexed_version <> version
                  AND (lease_owner IS NULL OR lease_until < {dialect.Now}) {dialect.SkipLocked})
            RETURNING id, text, attributes, version
            """, [("owner", owner), ("seconds", duration.TotalSeconds), ("uid", uid), ("ids", Json(ids))], ct, transaction).ConfigureAwait(false))
        {
            leased.Add(new LeasedRecord(new RecordKey(uid, row.GetString(0)), row.GetString(1), row.GetString(2), row.GetInt64(3)));
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return leased;
    });

    public Task<IReadOnlyList<string>> RenewAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct) => Guard<IReadOnlyList<string>>(async () =>
    {
        var held = new List<string>();
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            UPDATE {_p}records SET lease_until = {dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id IN {dialect.Strings("@ids")} AND lease_owner = @owner RETURNING id
            """, [("seconds", duration.TotalSeconds), ("uid", uid), ("ids", Json(ids)), ("owner", owner)], ct).ConfigureAwait(false))
            held.Add(row.GetString(0));
        return held;
    });

    public async Task<LoadEnd> CompleteLoadAsync(RecordKey key, string owner, long version, CancellationToken ct)
    {
        // Recorded even when a newer version has arrived meanwhile: this one is what the index holds.
        var latest = await Scalar($"""
            UPDATE {_p}records SET indexed_version = @version, lease_owner = NULL, lease_until = NULL
            WHERE collection_uid = @uid AND id = @id AND lease_owner = @owner RETURNING version
            """, [("version", version), ("uid", key.CollectionUid), ("id", key.Id), ("owner", owner)], ct).ConfigureAwait(false);
        if (latest is not null) return latest == version ? LoadEnd.Recorded : LoadEnd.Superseded;

        // The lease was lost, so somebody else may have written the index before or after us. Nobody can tell which
        // version it holds: take the record from whoever has it and have it loaded again.
        return await Once($"UPDATE {_p}records SET indexed_version = version - 1, lease_owner = NULL, lease_until = NULL WHERE collection_uid = @uid AND id = @id",
            [("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 0 ? LoadEnd.Gone : LoadEnd.Superseded;
    }

    public Task ReleaseAsync(string uid, string owner, CancellationToken ct) =>
        Once($"UPDATE {_p}records SET lease_owner = NULL, lease_until = NULL WHERE collection_uid = @uid AND lease_owner = @owner AND indexed_version <> version", [("uid", uid), ("owner", owner)], ct);

    public Task<IReadOnlyList<RecordKey>> ListLaggingAsync(string? uid, RecordKey? after, int limit, CancellationToken ct) => Guard<IReadOnlyList<RecordKey>>(async () =>
    {
        var keys = new List<RecordKey>();
        var values = new List<(string, object?)> { ("limit", limit) };
        var where = "indexed_version <> version";
        if (uid is not null)
        {
            where += " AND collection_uid = @uid";
            values.Add(("uid", uid));
        }

        if (after is { } key)
        {
            where += " AND (collection_uid, id) > (@afterUid, @afterId)";
            values.Add(("afterUid", key.CollectionUid));
            values.Add(("afterId", key.Id));
        }

        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT collection_uid, id FROM {_p}records WHERE {where} ORDER BY collection_uid, id LIMIT @limit", values, ct).ConfigureAwait(false))
            keys.Add(new RecordKey(row.GetString(0), row.GetString(1)));
        return keys;
    });

    public Task<SyncStatus> SyncStatusAsync(string? uid, CancellationToken ct) => Guard(async () =>
    {
        (string, object?)[] values = uid is null ? [] : [("uid", uid)];
        var scope = uid is null ? "" : " AND collection_uid = @uid";
        var status = new SyncStatus(0, 0, 0);
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN lease_owner IS NOT NULL AND lease_until < {dialect.Now} THEN 1 ELSE 0 END), 0),
                   (SELECT COUNT(*) FROM {_p}purges{(uid is null ? "" : " WHERE collection_uid = @uid")})
            FROM {_p}records WHERE indexed_version <> version{scope}
            """, values, ct).ConfigureAwait(false))
            status = new SyncStatus(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
        return status;
    });

    public Task<long?> CountLaggingAsync(string uid, CancellationToken ct) => Scalar($"""
        SELECT (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid AND r.indexed_version <> r.version) FROM {_p}collections c WHERE c.uid = @uid
        """, [("uid", uid)], ct);

    public Task<(long Records, long Indexed)> CountAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        var counts = (Records: 0L, Indexed: 0L);
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN indexed_version > 0 THEN 1 ELSE 0 END), 0) FROM {_p}records WHERE collection_uid = @uid
            """, [("uid", uid)], ct).ConfigureAwait(false))
            counts = (row.GetInt64(0), row.GetInt64(1));
        return counts;
    });

    private string SelectCollections => $"SELECT c.uid, c.namespace, c.name, c.description, c.attributes, c.created_at, (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid), (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid AND r.indexed_version <> r.version) FROM {_p}collections c";

    private async Task<CollectionRow?> FindAsync(DbConnection connection, string ns, string name, CancellationToken ct)
    {
        CollectionRow? found = null;
        await foreach (var row in QueryAsync(connection, SelectCollections + " WHERE c.namespace = @ns AND c.name = @name", [("ns", ns), ("name", name)], ct).ConfigureAwait(false))
            found = ReadCollection(row);
        return found;
    }

    private static CollectionRow ReadCollection(DbDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
        JsonSerializer.Deserialize<StoredAttribute[]>(row.GetString(4))!.Select(a => new AttributeDefinition(a.Name, Enum.Parse<AttributeType>(a.Type, true), a.Multi)).ToArray(),
        DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(5)), row.GetInt64(6), row.GetInt64(7));

    private static string Write(IEnumerable<AttributeDefinition> attributes) =>
        JsonSerializer.Serialize(attributes.Select(a => new StoredAttribute(a.Name, a.Type.ToString().ToLowerInvariant(), a.Multi)));

    private static string Json(IReadOnlyCollection<string> ids) => JsonSerializer.Serialize(ids);

    private Task<int> Once(string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        return await ExecuteAsync(connection, sql, values, ct).ConfigureAwait(false);
    });

    private Task<long?> Scalar(string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard(async () =>
    {
        long? value = null;
        await using var connection = await dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, sql, values, ct).ConfigureAwait(false)) value = row.GetInt64(0);
        return value;
    });

    private static async Task<int> ExecuteAsync(DbConnection connection, string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct, DbTransaction? transaction = null)
    {
        await using var command = Command(connection, sql, values, transaction);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<DbDataReader> QueryAsync(DbConnection connection, string sql, IReadOnlyList<(string, object?)> values, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, DbTransaction? transaction = null)
    {
        await using var command = Command(connection, sql, values, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) yield return reader;
    }

    private static DbCommand Command(DbConnection connection, string sql, IReadOnlyList<(string Name, object? Value)> values, DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (DbException e) when (dialect.IsRefusal(e))
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "store_refused", $"The {Kind} store at {Location} refused the operation (code {Code(e) ?? "unknown"}). Check the connection string's address, credentials and privileges.", "Store", null, e);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            throw DocentException.NotAvailable("store_unavailable", $"The {Kind} store at {Location} did not answer{(e is DbException d && Code(d) is { } code ? $" (code {code})" : "")}.", e, "Store");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "store_refused", $"The folder {Location} cannot be used for an instance: {e.GetType().Name}.", "Data Source", null, e);
        }
    }

    private static string? Code(DbException e) => e.SqlState ?? (e is Microsoft.Data.Sqlite.SqliteException s ? s.SqliteErrorCode.ToString(CultureInfo.InvariantCulture) : null);

    private sealed record StoredAttribute(string Name, string Type, bool Multi);
}
