using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Docent.Core;

namespace Docent.Storage;

/// <summary>The source of truth in a SQL database.</summary>
internal sealed class SqlRecordStore(SqlDialect dialect) : SqlStore(dialect), IRecordStore
{
    /// <summary>What a record is found by. The search text comes first, as a heading stands above its text: behind it, a model hardly heeds it.</summary>
    internal const string Searched = "CASE WHEN search_text IS NULL THEN text ELSE search_text || '\n' || text END";

    private readonly string _p = dialect.Prefix;

    public string Location => Dialect.Location;

    public string Kind => Dialect.Kind;

    public IIndexedItems Records { get; } = new SqlIndexedItems(dialect, ItemKind.Record, "records", $"SELECT id, id, {Searched} FROM {dialect.Prefix}records WHERE collection_uid = @uid AND id IN {dialect.Strings("@ids")}");

    public IDocumentStore Documents { get; } = new SqlDocumentStore(dialect);

    public ValueTask DisposeAsync() => Dialect.DisposeAsync();

    public Task<InstanceFacts?> ReadFactsAsync(CancellationToken ct) => Guard<InstanceFacts?>(async () =>
    {
        if (!await Dialect.ExistsAsync(ct).ConfigureAwait(false)) return null;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT name, value FROM {_p}instance", [], ct).ConfigureAwait(false))
            facts[row.GetString(0)] = row.GetString(1);
        if (facts.Count == 0) return null;
        int Number(string name) => int.Parse(facts[name], CultureInfo.InvariantCulture);
        if (Number("format") > InstanceFacts.CurrentFormat)
            throw DocentException.Conflicting("instance_format_too_new", $"The instance at {Location} has storage format {facts["format"]}; this version of docent reads up to {InstanceFacts.CurrentFormat}. Use the version that created it, or a later one.", "format");
        return new InstanceFacts(Number("format"), facts["state"],
            new EmbeddingSpace(facts["embedding_provider"], facts["embedding_model"], Number("embedding_dimensions"), facts["embedding_revision"]),
            new InstanceLimits(Number("max_text_length"), Number("max_batch_size"), Number("max_results"), Number("max_query_length"),
                facts.ContainsKey("max_passage_length") ? Number("max_passage_length") : DocentLimits.DefaultMaxPassageLength));
    });

    public Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct) => Guard(() => Dialect.LockCreationAsync(ct));

    public Task WriteFactsAsync(InstanceFacts facts, CancellationToken ct) => Guard(async () =>
    {
        await Dialect.PrepareAsync(ct).ConfigureAwait(false);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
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
            {SqlDocumentStore.Schema(_p)}
            """, [], ct, transaction).ConfigureAwait(false);

        // Format 3. Instances of earlier formats have the tables without these.
        foreach (var (table, column) in SqlDocumentStore.Added.Prepend(("records", "search_text")))
        {
            var has = false;
            await foreach (var _ in QueryAsync(connection, Dialect.HasColumn(table, column), [], ct, transaction).ConfigureAwait(false)) has = true;
            if (!has) await ExecuteAsync(connection, $"ALTER TABLE {_p}{table} ADD COLUMN {column} TEXT", [], ct, transaction).ConfigureAwait(false);
        }

        foreach (var (name, value) in new (string, object)[]
                 {
                     ("format", facts.Format), ("state", facts.State),
                     ("embedding_provider", facts.Space.Provider), ("embedding_model", facts.Space.Model),
                     ("embedding_dimensions", facts.Space.Dimensions), ("embedding_revision", facts.Space.Revision),
                     ("max_text_length", facts.Limits.MaxTextLength), ("max_batch_size", facts.Limits.MaxBatchSize),
                     ("max_results", facts.Limits.MaxResults), ("max_query_length", facts.Limits.MaxQueryLength),
                     ("max_passage_length", facts.Limits.MaxPassageLength),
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
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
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
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        return await FindAsync(connection, ns, name, ct).ConfigureAwait(false);
    });

    public Task<IReadOnlyList<CollectionRow>> ListCollectionsAsync(string? ns, CancellationToken ct) => Guard<IReadOnlyList<CollectionRow>>(async () =>
    {
        var rows = new List<CollectionRow>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"{SelectCollections}{(ns is null ? "" : " WHERE c.namespace = @ns")} ORDER BY c.namespace, c.name",
                           ns is null ? [] : [("ns", ns)], ct).ConfigureAwait(false))
            rows.Add(ReadCollection(row));
        return rows;
    });

    public Task<IReadOnlyDictionary<string, RecordCounts>> CountCollectionsAsync(string? ns, CancellationToken ct) =>
        CountCollectionsAsync(ns is null ? "" : "WHERE c.namespace = @value", ns, ct);

    public async Task<RecordCounts> CountCollectionAsync(string uid, CancellationToken ct) =>
        (await CountCollectionsAsync("WHERE c.uid = @value", uid, ct).ConfigureAwait(false)).GetValueOrDefault(uid);

    private Task<IReadOnlyDictionary<string, RecordCounts>> CountCollectionsAsync(string which, string? value, CancellationToken ct) => Guard<IReadOnlyDictionary<string, RecordCounts>>(async () =>
    {
        var counts = new Dictionary<string, RecordCounts>(StringComparer.Ordinal);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT c.uid, (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid),
                (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid AND r.indexed_version <> r.version)
            FROM {_p}collections c {which}
            """, value is null ? [] : [("value", value)], ct).ConfigureAwait(false))
            counts[row.GetString(0)] = new RecordCounts(row.GetInt64(1), row.GetInt64(2));
        return counts;
    });

    public Task<bool> DeleteCollectionAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Taking the collection's row first makes writers finish before, or find it gone after.
        if (await ExecuteAsync(connection, $"UPDATE {_p}collections SET name = name WHERE uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false) == 0) return false;
        await ExecuteAsync(connection, $"INSERT INTO {_p}purges (collection_uid) VALUES (@uid) ON CONFLICT DO NOTHING", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_p}records WHERE collection_uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, SqlDocumentStore.DeleteAll(_p), [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await ExecuteAsync(connection, $"DELETE FROM {_p}collections WHERE uid = @uid", [("uid", uid)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        Dialect.Forget();
        return true;
    });

    public Task<IReadOnlyList<string>> ListPurgesAsync(CancellationToken ct) => Guard<IReadOnlyList<string>>(async () =>
    {
        var uids = new List<string>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT collection_uid FROM {_p}purges", [], ct).ConfigureAwait(false)) uids.Add(row.GetString(0));
        return uids;
    });

    public Task CompletePurgeAsync(string uid, CancellationToken ct) =>
        Once($"DELETE FROM {_p}purges WHERE collection_uid = @uid", [("uid", uid)], ct);

    public Task<IReadOnlyList<WrittenRecord>?> WriteAsync(string uid, IReadOnlyList<RecordDraft> drafts, CancellationToken ct) => Guard<IReadOnlyList<WrittenRecord>?>(async () =>
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var written = new Dictionary<string, WrittenRecord>(StringComparer.Ordinal);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var alive = false;
        await foreach (var _ in QueryAsync(connection, $"SELECT uid FROM {_p}collections WHERE uid = @uid {Dialect.ShareLock}", [("uid", uid)], ct, transaction).ConfigureAwait(false)) alive = true;
        if (!alive) return null;

        // One order for every writer, so that two batches never wait for each other.
        foreach (var draft in drafts.OrderBy(d => d.Id, StringComparer.Ordinal))
        {
            await foreach (var row in QueryAsync(connection, $"""
                INSERT INTO {_p}records AS r (collection_uid, id, text, search_text, attributes, anchor, hash, version, indexed_version, created_at, updated_at)
                VALUES (@uid, @id, @text, @search, @attributes, @anchor, @hash, 1, 0, @now, @now)
                ON CONFLICT (collection_uid, id) DO UPDATE
                SET text = excluded.text, search_text = excluded.search_text, attributes = excluded.attributes, anchor = excluded.anchor, hash = excluded.hash,
                    version = r.version + 1, updated_at = excluded.updated_at
                WHERE r.hash <> excluded.hash
                RETURNING version, indexed_version
                """,
                [("uid", uid), ("id", draft.Id), ("text", draft.Text), ("search", draft.SearchText), ("attributes", draft.Attributes), ("anchor", draft.Anchor), ("hash", draft.Hash), ("now", now)], ct, transaction).ConfigureAwait(false))
            {
                written[draft.Id] = new WrittenRecord(draft.Id, row.GetInt64(0), row.GetInt64(0) == 1 ? PutOutcome.Created : PutOutcome.Replaced, row.GetInt64(1));
            }

            if (written.ContainsKey(draft.Id)) continue;
            await foreach (var row in QueryAsync(connection, $"SELECT version, indexed_version FROM {_p}records WHERE collection_uid = @uid AND id = @id", [("uid", uid), ("id", draft.Id)], ct, transaction).ConfigureAwait(false))
                written[draft.Id] = new WrittenRecord(draft.Id, row.GetInt64(0), PutOutcome.Unchanged, row.GetInt64(1));
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (written.Values.Any(w => w.Outcome == PutOutcome.Replaced)) Dialect.Forget();
        return [.. drafts.Select(d => written[d.Id])];
    });

    public Task<IReadOnlyList<RecordRow>> ReadAsync(string uid, IReadOnlyCollection<string> ids, CancellationToken ct) => Guard<IReadOnlyList<RecordRow>>(async () =>
    {
        var rows = new List<RecordRow>(ids.Count);
        if (ids.Count == 0) return rows;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT id, text, attributes, anchor, version, indexed_version, created_at, updated_at, search_text
            FROM {_p}records WHERE collection_uid = @uid AND id IN {Dialect.Strings("@ids")}
            """, [("uid", uid), ("ids", Json(ids))], ct).ConfigureAwait(false))
        {
            rows.Add(new RecordRow(row.GetString(0), row.GetString(1), row.IsDBNull(8) ? null : row.GetString(8), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), row.GetInt64(4), row.GetInt64(5),
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6)), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(7))));
        }

        return rows;
    });

    public Task<SyncStatus> SyncStatusAsync(string? uid, CancellationToken ct) => Guard(async () =>
    {
        (string, object?)[] values = uid is null ? [] : [("uid", uid)];
        var scope = uid is null ? "" : " AND collection_uid = @uid";
        var status = new SyncStatus(0, 0, 0);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN lease_owner IS NOT NULL AND lease_until < {Dialect.Now} THEN 1 ELSE 0 END), 0),
                   (SELECT COUNT(*) FROM {_p}purges{(uid is null ? "" : " WHERE collection_uid = @uid")}),
                   (SELECT COUNT(*) FROM {_p}documents WHERE indexed_version <> version{scope}),
                   (SELECT COUNT(*) FROM {_p}documents WHERE indexed_version <> version AND lease_owner IS NOT NULL AND lease_until < {Dialect.Now}{scope})
            FROM {_p}records WHERE indexed_version <> version{scope}
            """, values, ct).ConfigureAwait(false))
            status = new SyncStatus(row.GetInt64(0), row.GetInt64(1) + row.GetInt64(4), row.GetInt64(2), row.GetInt64(3));
        return status;
    });

    public Task<long?> CountLaggingAsync(string uid, CancellationToken ct) => Scalar($"""
        SELECT (SELECT COUNT(*) FROM {_p}records r WHERE r.collection_uid = c.uid AND r.indexed_version <> r.version) FROM {_p}collections c WHERE c.uid = @uid
        """, [("uid", uid)], ct);

    public Task<(long Records, long Indexed)> CountAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        var counts = (Records: 0L, Indexed: 0L);
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN indexed_version > 0 THEN 1 ELSE 0 END), 0) FROM {_p}records WHERE collection_uid = @uid
            """, [("uid", uid)], ct).ConfigureAwait(false))
            counts = (row.GetInt64(0), row.GetInt64(1));
        return counts;
    });

    private string SelectCollections => $"SELECT c.uid, c.namespace, c.name, c.description, c.attributes, c.created_at FROM {_p}collections c";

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
        DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(5)));

    private static string Write(IEnumerable<AttributeDefinition> attributes) =>
        JsonSerializer.Serialize(attributes.Select(a => new StoredAttribute(a.Name, a.Type.ToString().ToLowerInvariant(), a.Multi)));

    private sealed record StoredAttribute(string Name, string Type, bool Multi);
}
