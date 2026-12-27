using Docent.Core;

namespace Docent.Storage;

/// <summary>One table of items that are loaded into the index.</summary>
/// <param name="dialect">The database.</param>
/// <param name="kind">What the items are.</param>
/// <param name="table">Their table. It has an ID within a collection, attributes, two versions and a lease.</param>
/// <param name="parts">Selects item ID, part ID and text, in order, for the items in <c>@ids</c>.</param>
/// <param name="deleteParts">Deletes the parts of the item <c>@id</c>, when they are kept apart from it.</param>
internal sealed class SqlIndexedItems(SqlDialect dialect, ItemKind kind, string table, string parts, string? deleteParts = null) : SqlStore(dialect), IIndexedItems
{
    private readonly string _table = dialect.Prefix + table;

    public ItemKind Kind => kind;

    public async Task<bool> MarkNotIndexedAsync(ItemKey key, CancellationToken ct) =>
        await Once($"UPDATE {_table} SET indexed_version = 0 WHERE collection_uid = @uid AND id = @id", [("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 1;

    public async Task<bool?> LeaseForDeletionAsync(ItemKey key, string owner, TimeSpan duration, CancellationToken ct)
    {
        if (await Once($"""
            UPDATE {_table} SET indexed_version = 0, lease_owner = @owner, lease_until = {Dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id = @id AND (lease_owner IS NULL OR lease_until < {Dialect.Now})
            """, [("owner", owner), ("seconds", duration.TotalSeconds), ("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 1) return true;
        return await Scalar($"SELECT 1 FROM {_table} WHERE collection_uid = @uid AND id = @id", [("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) is null ? null : false;
    }

    public Task<bool> DeleteLeasedAsync(ItemKey key, string owner, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await ExecuteAsync(connection, $"DELETE FROM {_table} WHERE collection_uid = @uid AND id = @id AND lease_owner = @owner",
                [("uid", key.CollectionUid), ("id", key.Id), ("owner", owner)], ct, transaction).ConfigureAwait(false) == 0) return false;
        if (deleteParts is not null) await ExecuteAsync(connection, deleteParts, [("uid", key.CollectionUid), ("id", key.Id)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        Dialect.Forget();
        return true;
    });

    public Task<IReadOnlyList<LeasedItem>> LeaseAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct) => Guard<IReadOnlyList<LeasedItem>>(async () =>
    {
        var leased = new List<(string Id, string Attributes, long Version)>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            UPDATE {_table} SET lease_owner = @owner, lease_until = {Dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id IN (
                SELECT id FROM {_table}
                WHERE collection_uid = @uid AND id IN {Dialect.Strings("@ids")} AND indexed_version <> version
                  AND (lease_owner IS NULL OR lease_until < {Dialect.Now}) {Dialect.SkipLocked})
            RETURNING id, attributes, version
            """, [("owner", owner), ("seconds", duration.TotalSeconds), ("uid", uid), ("ids", Json(ids))], ct, transaction).ConfigureAwait(false))
            leased.Add((row.GetString(0), row.GetString(1), row.GetInt64(2)));

        // Writers of an item take its row first, so the parts read here belong to the version just read.
        var texts = leased.ToDictionary(l => l.Id, _ => new List<ItemPart>(), StringComparer.Ordinal);
        if (leased.Count > 0)
            await foreach (var row in QueryAsync(connection, parts, [("uid", uid), ("ids", Json(texts.Keys))], ct, transaction).ConfigureAwait(false))
                texts[row.GetString(0)].Add(new ItemPart(row.GetString(1), row.GetString(2)));
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return [.. leased.Select(l => new LeasedItem(new ItemKey(Kind, uid, l.Id), l.Version, l.Attributes, texts[l.Id]))];
    });

    public Task<IReadOnlyList<string>> RenewAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct) => Guard<IReadOnlyList<string>>(async () =>
    {
        var held = new List<string>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            UPDATE {_table} SET lease_until = {Dialect.Now} + @seconds
            WHERE collection_uid = @uid AND id IN {Dialect.Strings("@ids")} AND lease_owner = @owner RETURNING id
            """, [("seconds", duration.TotalSeconds), ("uid", uid), ("ids", Json(ids)), ("owner", owner)], ct).ConfigureAwait(false))
            held.Add(row.GetString(0));
        return held;
    });

    public async Task<LoadEnd> CompleteLoadAsync(ItemKey key, string owner, long version, CancellationToken ct)
    {
        // Recorded even when a newer version has arrived meanwhile: this one is what the index holds.
        var latest = await Scalar($"""
            UPDATE {_table} SET indexed_version = @version, lease_owner = NULL, lease_until = NULL
            WHERE collection_uid = @uid AND id = @id AND lease_owner = @owner RETURNING version
            """, [("version", version), ("uid", key.CollectionUid), ("id", key.Id), ("owner", owner)], ct).ConfigureAwait(false);
        if (latest is not null) return latest == version ? LoadEnd.Recorded : LoadEnd.Superseded;

        // The lease was lost, so somebody else may have written the index before or after us. Nobody can tell which
        // version it holds: take the item from whoever has it and have it loaded again.
        return await Once($"UPDATE {_table} SET indexed_version = version - 1, lease_owner = NULL, lease_until = NULL WHERE collection_uid = @uid AND id = @id",
            [("uid", key.CollectionUid), ("id", key.Id)], ct).ConfigureAwait(false) == 0 ? LoadEnd.Gone : LoadEnd.Superseded;
    }

    public Task ReleaseAsync(string uid, string owner, CancellationToken ct) =>
        Once($"UPDATE {_table} SET lease_owner = NULL, lease_until = NULL WHERE collection_uid = @uid AND lease_owner = @owner AND indexed_version <> version", [("uid", uid), ("owner", owner)], ct);

    public Task<IReadOnlyList<string>> StillLaggingAsync(string uid, IReadOnlyCollection<string> ids, CancellationToken ct) => Guard<IReadOnlyList<string>>(async () =>
    {
        var lagging = new List<string>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT id FROM {_table} WHERE collection_uid = @uid AND id IN {Dialect.Strings("@ids")} AND indexed_version <> version",
                           [("uid", uid), ("ids", Json(ids))], ct).ConfigureAwait(false))
            lagging.Add(row.GetString(0));
        return lagging;
    });

    public Task<IReadOnlyList<ItemKey>> ListLaggingAsync(string? uid, ItemKey? after, int limit, CancellationToken ct) => Guard<IReadOnlyList<ItemKey>>(async () =>
    {
        var keys = new List<ItemKey>();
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

        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT collection_uid, id FROM {_table} WHERE {where} ORDER BY collection_uid, id LIMIT @limit", values, ct).ConfigureAwait(false))
            keys.Add(new ItemKey(Kind, row.GetString(0), row.GetString(1)));
        return keys;
    });
}
