using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Docent.Core;

namespace Docent.Storage;

/// <summary>The documents' side of the source of truth.</summary>
internal sealed class SqlDocumentStore(SqlDialect dialect) : SqlStore(dialect), IDocumentStore
{
    private const string Columns = "d.id, d.name, d.from_folder, d.hash, d.size, d.modified, d.reader, d.state, d.reason, d.detail, d.attributes, d.passages, d.version, d.indexed_version, d.updated_at, d.pages";
    private const string PassageColumns = "p.document_id, p.version, p.ordinal, p.start_at, p.end_at, p.page, p.headings, p.tokens, p.text, p.origin, p.search_text";

    /// <summary>The one rule of what a search may show: the latest text of a readable document, all of it in the index.</summary>
    private const string Visible = $"d.state = '{DocumentRow.Readable}' AND d.indexed_version = d.version";

    private const string NotCovered = "d.reason IS NOT NULL";

    /// <summary>A file whose reading was interrupted is not a document yet. What was read of it waits so long, in milliseconds.</summary>
    private const long KeepUnused = 24 * 60 * 60 * 1000;

    private readonly string _p = dialect.Prefix;

    public IIndexedItems Items { get; } = new SqlIndexedItems(dialect, ItemKind.Document, "documents",
        $"SELECT document_id, id, {SqlRecordStore.Searched} FROM {dialect.Prefix}passages WHERE document_id IN {dialect.Strings("@ids")} ORDER BY document_id, ordinal",
        $"""
        DELETE FROM {dialect.Prefix}passages WHERE document_id = @id;
        DELETE FROM {dialect.Prefix}page_readings WHERE collection_uid = @uid AND {Orphaned(dialect.Prefix)};
        """);

    public IPageStore Pages { get; } = new SqlPageStore(dialect);

    /// <summary>What was read from the pages of a file that no document comes from.</summary>
    internal static string Orphaned(string p) => $"hash NOT IN (SELECT hash FROM {p}documents WHERE collection_uid = @uid AND hash IS NOT NULL)";

    public static string Schema(string p) => $"""
        CREATE TABLE IF NOT EXISTS {p}documents (
            collection_uid TEXT NOT NULL REFERENCES {p}collections (uid), id TEXT NOT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
            from_folder INTEGER NOT NULL, hash TEXT, size BIGINT NOT NULL, modified BIGINT NOT NULL, reader TEXT NOT NULL,
            state TEXT NOT NULL, reason TEXT, detail TEXT, attributes TEXT NOT NULL, text TEXT NOT NULL, digest TEXT NOT NULL,
            passages BIGINT NOT NULL, version BIGINT NOT NULL, indexed_version BIGINT NOT NULL, created_at BIGINT NOT NULL, updated_at BIGINT NOT NULL,
            lease_owner TEXT, lease_until DOUBLE PRECISION, pages TEXT, tables TEXT, PRIMARY KEY (collection_uid, id), UNIQUE (collection_uid, name_key));
        CREATE INDEX IF NOT EXISTS documents_lagging ON {p}documents (collection_uid, id) WHERE indexed_version <> version;
        CREATE TABLE IF NOT EXISTS {p}passages (
            id TEXT PRIMARY KEY, document_id TEXT NOT NULL, version BIGINT NOT NULL, ordinal INTEGER NOT NULL, start_at INTEGER NOT NULL,
            end_at INTEGER NOT NULL, page INTEGER, headings TEXT NOT NULL, tokens INTEGER, text TEXT NOT NULL, origin TEXT, search_text TEXT);
        CREATE INDEX IF NOT EXISTS passages_document ON {p}passages (document_id, ordinal);
        CREATE TABLE IF NOT EXISTS {p}folders (
            collection_uid TEXT PRIMARY KEY, path TEXT NOT NULL, runs BIGINT NOT NULL, finished_run BIGINT NOT NULL, finished_at BIGINT);
        CREATE TABLE IF NOT EXISTS {p}page_readings (
            collection_uid TEXT NOT NULL, hash TEXT NOT NULL, page INTEGER NOT NULL, reader TEXT NOT NULL, text TEXT NOT NULL,
            unclear INTEGER NOT NULL, problem TEXT, saved_at BIGINT NOT NULL, PRIMARY KEY (collection_uid, hash, page, reader));
        """;

    /// <summary>The columns that instances of earlier formats lack.</summary>
    public static IReadOnlyList<(string Table, string Column)> Added { get; } = [("documents", "pages"), ("documents", "tables"), ("passages", "origin"), ("passages", "search_text")];

    /// <summary>Removes a collection's documents within the transaction that removes the collection.</summary>
    public static string DeleteAll(string p) => $"""
        DELETE FROM {p}passages WHERE document_id IN (SELECT id FROM {p}documents WHERE collection_uid = @uid);
        DELETE FROM {p}documents WHERE collection_uid = @uid;
        DELETE FROM {p}folders WHERE collection_uid = @uid;
        DELETE FROM {p}page_readings WHERE collection_uid = @uid;
        """;

    public Task<WrittenDocument?> WriteAsync(string uid, DocumentDraft draft, CancellationToken ct) => Guard<WrittenDocument?>(async () =>
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readable = draft.Passages.Count > 0;
        (string, object?)[] values =
        [
            ("uid", uid), ("id", Guid.NewGuid().ToString("N")), ("name", draft.Name), ("key", Key(draft.Name)), ("from_folder", draft.FromFolder ? 1 : 0),
            ("hash", draft.File.Hash), ("size", draft.File.Size), ("modified", draft.File.Modified), ("reader", draft.File.Reader),
            ("state", readable ? DocumentRow.Readable : DocumentRow.Unreadable), ("reason", draft.Extraction.Reason), ("detail", draft.Extraction.Detail),
            ("attributes", draft.Attributes), ("text", draft.Extraction.Text), ("digest", Digest(draft)), ("passages", (long)draft.Passages.Count), ("now", now),
            ("pages", draft.Extraction.Pages is { } facts ? JsonSerializer.Serialize(facts) : null),
            ("tables", readable && DataTable.Of(draft.Extraction) is { Count: > 0 } tables ? JsonSerializer.Serialize(tables, Plain) : null),
        ];
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await AliveAsync(connection, transaction, uid, ct).ConfigureAwait(false)) return null;

        string? before = null;
        var amended = false;
        await foreach (var row in QueryAsync(connection, $"SELECT hash FROM {_p}documents WHERE collection_uid = @uid AND name_key = @key", [("uid", uid), ("key", Key(draft.Name))], ct, transaction).ConfigureAwait(false)) before = Text(row, 0);

        // Where there is nothing to load, nothing is behind.
        var written = await OneAsync(PutOutcome.Created, $"""
            INSERT INTO {_p}documents (collection_uid, id, name, name_key, from_folder, hash, size, modified, reader, state, reason, detail, attributes, text, digest, passages, version, indexed_version, created_at, updated_at, pages, tables)
            VALUES (@uid, @id, @name, @key, @from_folder, @hash, @size, @modified, @reader, @state, @reason, @detail, COALESCE(@attributes, '{"{}"}'), @text, @digest, @passages, 1, {(readable ? 0 : 1)}, @now, @now, @pages, @tables)
            ON CONFLICT (collection_uid, name_key) DO NOTHING RETURNING id, version, indexed_version
            """).ConfigureAwait(false)
            ?? await AmendAsync().ConfigureAwait(false)
            ?? await OneAsync(PutOutcome.Replaced, $"""
            UPDATE {_p}documents SET from_folder = @from_folder, hash = @hash, size = @size, modified = @modified, reader = @reader, state = @state, reason = @reason, detail = @detail,
                attributes = COALESCE(@attributes, attributes), text = @text, digest = @digest, passages = @passages, version = version + 1, updated_at = @now, pages = @pages, tables = @tables
            WHERE collection_uid = @uid AND name_key = @key AND (digest <> @digest OR attributes <> COALESCE(@attributes, attributes)) RETURNING id, version, indexed_version
            """).ConfigureAwait(false);
        if (written is null)
        {
            // The file may differ while its text does not, and what was withheld shows again.
            written = await OneAsync(PutOutcome.Unchanged, $"""
                UPDATE {_p}documents SET from_folder = @from_folder, hash = @hash, size = @size, modified = @modified, reader = @reader, state = @state, reason = @reason, detail = @detail, pages = @pages, tables = @tables
                WHERE collection_uid = @uid AND name_key = @key RETURNING id, version, indexed_version
                """).ConfigureAwait(false);
        }
        else if (!amended)
        {
            await ExecuteAsync(connection, $"DELETE FROM {_p}passages WHERE document_id = @id", [("id", written.Id)], ct, transaction).ConfigureAwait(false);
            for (var i = 0; i < draft.Passages.Count; i++)
            {
                var passage = draft.Passages[i];
                await ExecuteAsync(connection, $"""
                    INSERT INTO {_p}passages (id, document_id, version, ordinal, start_at, end_at, page, headings, tokens, text, origin, search_text)
                    VALUES (@part, @id, @version, @ordinal, @start, @end, @page, @headings, @tokens, @text, @origin, @search)
                    """,
                    [("part", new PassageLocation(written.Id, written.Version, i + 1).ToString()), ("id", written.Id), ("version", written.Version), ("ordinal", i + 1),
                        ("start", passage.Start), ("end", passage.End), ("page", passage.Page), ("headings", Json(passage.Headings)), ("tokens", passage.Tokens),
                        ("text", draft.Extraction.Text[passage.Start..passage.End]), ("origin", Origin(passage.Origin)), ("search", passage.SearchText)], ct, transaction).ConfigureAwait(false);
            }
        }

        // What was read from the pages of a file that is gone, or by another model, serves nobody any more.
        await ExecuteAsync(connection, $"""
            DELETE FROM {_p}page_readings WHERE collection_uid = @uid
                AND ((hash = @hash AND reader <> COALESCE(@reader, reader)) OR ({Orphaned(_p)} AND (hash = @before OR saved_at < @old)))
            """, [("uid", uid), ("hash", draft.File.Hash ?? ""), ("reader", draft.Extraction.Pages?.Reader), ("before", before ?? ""), ("old", now - KeepUnused)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (written is { Outcome: PutOutcome.Replaced }) Dialect.Forget();
        return written ?? throw DocentException.NotAvailable("document_changed", $"The document '{draft.Name}' was deleted while it was being stored. Store it again.", subject: draft.Name);

        // Where every passage is searched by the same words as before, only what is said about it is new. The index needs none of that.
        async Task<WrittenDocument?> AmendAsync()
        {
            (string Id, long Version)? same = null;
            await foreach (var row in QueryAsync(connection, $"""
                SELECT id, version FROM {_p}documents
                WHERE collection_uid = @uid AND name_key = @key AND digest <> @digest AND text = @text AND passages = @passages AND passages > 0 AND attributes = COALESCE(@attributes, attributes)
                """, values, ct, transaction).ConfigureAwait(false)) same = (row.GetString(0), row.GetInt64(1));
            if (same is not { } known) return null;

            var at = 0;
            var differs = false;
            await foreach (var row in QueryAsync(connection, $"SELECT start_at, end_at, search_text FROM {_p}passages WHERE document_id = @id ORDER BY ordinal", [("id", known.Id)], ct, transaction).ConfigureAwait(false))
            {
                var passage = at < draft.Passages.Count ? draft.Passages[at] : null;
                differs |= passage is null || (passage.Start, passage.End, passage.SearchText) != (row.GetInt32(0), row.GetInt32(1), Text(row, 2));
                at++;
            }

            if (differs || at != draft.Passages.Count) return null;
            WrittenDocument? result = null;
            await foreach (var row in QueryAsync(connection, $"""
                UPDATE {_p}documents SET from_folder = @from_folder, hash = @hash, size = @size, modified = @modified, reader = @reader, state = @state, reason = @reason, detail = @detail,
                    digest = @digest, updated_at = @now, pages = @pages, tables = @tables
                WHERE collection_uid = @uid AND name_key = @key AND version = @seen AND text = @text RETURNING id, version, indexed_version
                """, [.. values, ("seen", known.Version)], ct, transaction).ConfigureAwait(false))
                result = new WrittenDocument(row.GetString(0), row.GetInt64(1), PutOutcome.Replaced, row.GetInt64(2));
            if (result is null) return null;
            for (var i = 0; i < draft.Passages.Count; i++)
            {
                var passage = draft.Passages[i];
                await ExecuteAsync(connection, $"UPDATE {_p}passages SET page = @page, headings = @headings, tokens = @tokens, origin = @origin WHERE document_id = @id AND ordinal = @ordinal",
                    [("page", passage.Page), ("headings", Json(passage.Headings)), ("tokens", passage.Tokens), ("origin", Origin(passage.Origin)), ("id", result.Id), ("ordinal", i + 1)], ct, transaction).ConfigureAwait(false);
            }

            amended = true;
            return result;
        }

        async Task<WrittenDocument?> OneAsync(PutOutcome outcome, string sql)
        {
            WrittenDocument? result = null;
            await foreach (var row in QueryAsync(connection, sql, values, ct, transaction).ConfigureAwait(false))
                result = new WrittenDocument(row.GetString(0), row.GetInt64(1), outcome, row.GetInt64(2));
            return result;
        }
    });

    public Task ConfirmAsync(string uid, string id, FileFacts file, CancellationToken ct) => Once($"""
        UPDATE {_p}documents SET from_folder = 1, hash = @hash, size = @size, modified = @modified, reader = @reader WHERE collection_uid = @uid AND id = @id
        """, [("uid", uid), ("id", id), ("hash", file.Hash), ("size", file.Size), ("modified", file.Modified), ("reader", file.Reader)], ct);

    public Task<WrittenDocument?> ChangeAttributesAsync(string uid, string id, string attributes, CancellationToken ct) => Guard(async () =>
    {
        WrittenDocument? written = null;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            UPDATE {_p}documents SET attributes = @attributes, version = version + 1, updated_at = @now
            WHERE collection_uid = @uid AND id = @id AND attributes <> @attributes RETURNING version, indexed_version
            """, [("attributes", attributes), ("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("uid", uid), ("id", id)], ct, transaction).ConfigureAwait(false))
            written = new WrittenDocument(id, row.GetInt64(0), PutOutcome.Replaced, row.GetInt64(1));
        if (written is not null)
            await ExecuteAsync(connection, $"UPDATE {_p}passages SET version = @version, id = document_id || '/' || CAST(@version AS TEXT) || '/' || CAST(ordinal AS TEXT) WHERE document_id = @id",
                [("version", written.Version), ("id", id)], ct, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return written;
    });

    public Task WithholdAsync(string uid, string id, string reason, string detail, CancellationToken ct) => Once($"""
        UPDATE {_p}documents SET state = CASE WHEN passages > 0 THEN '{DocumentRow.Withheld}' ELSE state END, reason = @reason, detail = @detail, modified = 0 WHERE collection_uid = @uid AND id = @id
        """, [("uid", uid), ("id", id), ("reason", reason), ("detail", detail)], ct);

    public async Task<bool> RenameAsync(string uid, string id, string from, string to, FileFacts file, CancellationToken ct) => await Once($"""
        UPDATE {_p}documents SET name = @to, name_key = @toKey, size = @size, modified = @modified, updated_at = @now
        WHERE collection_uid = @uid AND id = @id AND name_key = @fromKey AND NOT EXISTS (SELECT 1 FROM {_p}documents o WHERE o.collection_uid = @uid AND o.name_key = @toKey)
        """, [("to", to), ("toKey", Key(to)), ("size", file.Size), ("modified", file.Modified), ("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("uid", uid), ("id", id), ("fromKey", Key(from))], ct).ConfigureAwait(false) == 1;

    public Task<IReadOnlyList<DocumentRow>> ListAsync(string uid, CancellationToken ct) => RowsAsync("ORDER BY d.name", [("uid", uid)], ct);

    public Task<IReadOnlyList<DocumentRow>> ListHoldingAsync(string uid, IReadOnlyCollection<string> strings, CancellationToken ct) => RowsAsync(
        $"AND d.state = '{DocumentRow.Readable}' {string.Concat(strings.Select((_, i) => $"AND {Dialect.Holds("d.text", $"@s{i}")} "))}ORDER BY d.name",
        [("uid", uid), .. strings.Select((s, i) => ($"s{i}", (object?)s))], ct);

    public async Task<DocumentRow?> FindAsync(string uid, string name, CancellationToken ct) =>
        (await RowsAsync("AND d.name_key = @key", [("uid", uid), ("key", Key(name))], ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<IReadOnlyCollection<string>> FindIdsAsync(string uid, IReadOnlyCollection<string> names, CancellationToken ct) =>
        [.. (await RowsAsync($"AND d.name_key IN {Dialect.Strings("@keys")}", [("uid", uid), ("keys", Json([.. names.Select(Key)]))], ct).ConfigureAwait(false)).Select(d => d.Id)];

    public async Task<DocumentRow?> GetAsync(string uid, string id, CancellationToken ct) =>
        (await RowsAsync("AND d.id = @id", [("uid", uid), ("id", id)], ct).ConfigureAwait(false)).SingleOrDefault();

    public Task<(DocumentRow Row, string Text)?> ReadTextAsync(string uid, string id, CancellationToken ct) => Guard<(DocumentRow, string)?>(async () =>
    {
        (DocumentRow, string)? found = null;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT {Columns}, d.text FROM {_p}documents d WHERE d.collection_uid = @uid AND d.id = @id", [("uid", uid), ("id", id)], ct).ConfigureAwait(false))
            found = (ReadDocument(row, 0), row.GetString(16));
        return found;
    });

    public Task<IReadOnlyList<DataTable>?> ReadTablesAsync(string uid, string id, CancellationToken ct) => Guard<IReadOnlyList<DataTable>?>(async () =>
    {
        string? tables = null;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT tables FROM {_p}documents WHERE collection_uid = @uid AND id = @id AND state = '{DocumentRow.Readable}'", [("uid", uid), ("id", id)], ct).ConfigureAwait(false)) tables = Text(row, 0);
        return tables is null ? null : JsonSerializer.Deserialize<DataTable[]>(tables, Plain);
    });

    public Task<IReadOnlyList<PassageRow>> ReadPassagesAsync(string id, long version, int from, int to, CancellationToken ct) => Guard<IReadOnlyList<PassageRow>>(async () =>
    {
        var rows = new List<PassageRow>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT {PassageColumns} FROM {_p}passages p WHERE p.document_id = @id AND p.version = @version AND p.ordinal BETWEEN @from AND @to ORDER BY p.ordinal",
                           [("id", id), ("version", version), ("from", from), ("to", to)], ct).ConfigureAwait(false))
            rows.Add(ReadPassage(row));
        return rows;
    });

    public Task<IReadOnlyList<(string Part, PassageRow Passage, DocumentRow Document)>> ReadVisibleAsync(string uid, IReadOnlyCollection<string> parts, CancellationToken ct) => Guard<IReadOnlyList<(string, PassageRow, DocumentRow)>>(async () =>
    {
        var rows = new List<(string, PassageRow, DocumentRow)>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT {PassageColumns}, {Columns}, p.id FROM {_p}passages p JOIN {_p}documents d ON d.id = p.document_id AND d.version = p.version
            WHERE d.collection_uid = @uid AND p.id IN {Dialect.Strings("@parts")} AND {Visible}
            """, [("uid", uid), ("parts", Json(parts))], ct).ConfigureAwait(false))
            rows.Add((row.GetString(27), ReadPassage(row), ReadDocument(row, 11)));
        return rows;
    });

    public Task<IReadOnlyList<DocumentRow>> ListNotCoveredAsync(string uid, int limit, CancellationToken ct) =>
        RowsAsync($"AND {NotCovered} ORDER BY d.name LIMIT @limit", [("uid", uid), ("limit", limit)], ct);

    public Task<IReadOnlyDictionary<string, DocumentCounts>> CountAsync(string? uid, CancellationToken ct) => Guard<IReadOnlyDictionary<string, DocumentCounts>>(async () =>
    {
        var counts = new Dictionary<string, DocumentCounts>(StringComparer.Ordinal);
        (string, object?)[] values = uid is null ? [] : [("uid", uid)];
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"""
            SELECT d.collection_uid, SUM(CASE WHEN d.name LIKE '%/' THEN 0 ELSE 1 END), SUM(CASE WHEN {Visible} THEN 1 ELSE 0 END),
                SUM(CASE WHEN d.state = '{DocumentRow.Readable}' AND d.indexed_version <> d.version THEN 1 ELSE 0 END),
                SUM(CASE WHEN {NotCovered} THEN 1 ELSE 0 END), CAST(SUM(CASE WHEN {Visible} THEN d.passages ELSE 0 END) AS BIGINT)
            FROM {_p}documents d {(uid is null ? "" : "WHERE d.collection_uid = @uid")} GROUP BY d.collection_uid
            """, values, ct).ConfigureAwait(false))
            counts[row.GetString(0)] = new DocumentCounts(row.GetInt64(1), row.GetInt64(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), null);
        await foreach (var row in QueryAsync(connection, $"SELECT collection_uid, path, finished_at, runs, finished_run FROM {_p}folders {(uid is null ? "" : "WHERE collection_uid = @uid")}", values, ct).ConfigureAwait(false))
        {
            var folder = new FolderState(row.GetString(1), row.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(2)), row.GetInt64(4) < row.GetInt64(3));
            counts[row.GetString(0)] = counts.GetValueOrDefault(row.GetString(0), DocumentCounts.None) with { Folder = folder };
        }

        return counts;
    });

    public Task<string?> FolderAsync(string uid, CancellationToken ct) => Guard(async () =>
    {
        string? path = null;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT path FROM {_p}folders WHERE collection_uid = @uid", [("uid", uid)], ct).ConfigureAwait(false)) path = row.GetString(0);
        return path;
    });

    public Task<long> BeginRunAsync(string uid, string folder, CancellationToken ct) => Guard(async () =>
    {
        var run = 0L;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await AliveAsync(connection, transaction, uid, ct).ConfigureAwait(false))
            await foreach (var row in QueryAsync(connection, $"""
                INSERT INTO {_p}folders AS f (collection_uid, path, runs, finished_run) VALUES (@uid, @path, 1, 0)
                ON CONFLICT (collection_uid) DO UPDATE SET path = excluded.path, runs = f.runs + 1 RETURNING runs
                """, [("uid", uid), ("path", folder)], ct, transaction).ConfigureAwait(false))
                run = row.GetInt64(0);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return run;
    });

    public Task FinishRunAsync(string uid, long run, CancellationToken ct) =>
        Once($"UPDATE {_p}folders SET finished_run = @run, finished_at = @now WHERE collection_uid = @uid AND finished_run < @run",
            [("run", run), ("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("uid", uid)], ct);

    private async Task<bool> AliveAsync(DbConnection connection, DbTransaction transaction, string uid, CancellationToken ct)
    {
        var alive = false;
        await foreach (var _ in QueryAsync(connection, $"SELECT uid FROM {_p}collections WHERE uid = @uid {Dialect.ShareLock}", [("uid", uid)], ct, transaction).ConfigureAwait(false)) alive = true;
        return alive;
    }

    private Task<IReadOnlyList<DocumentRow>> RowsAsync(string rest, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard<IReadOnlyList<DocumentRow>>(async () =>
    {
        var rows = new List<DocumentRow>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT {Columns} FROM {_p}documents d WHERE d.collection_uid = @uid {rest}", values, ct).ConfigureAwait(false)) rows.Add(ReadDocument(row, 0));
        return rows;
    });

    private static DocumentRow ReadDocument(DbDataReader row, int at) => new(
        row.GetString(at), row.GetString(at + 1), row.GetInt32(at + 2) != 0, new FileFacts(Text(row, at + 3), row.GetInt64(at + 4), row.GetInt64(at + 5), row.GetString(at + 6)),
        row.GetString(at + 7), Text(row, at + 8), Text(row, at + 9), row.GetString(at + 10), row.GetInt64(at + 11), row.GetInt64(at + 12), row.GetInt64(at + 13),
        DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(at + 14)), Text(row, at + 15) is { } pages ? JsonSerializer.Deserialize<PageFacts>(pages) : null);

    private static PassageRow ReadPassage(DbDataReader row) => new(
        row.GetString(0), row.GetInt64(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4), row.IsDBNull(5) ? null : row.GetInt32(5),
        JsonSerializer.Deserialize<string[]>(row.GetString(6))!, row.IsDBNull(7) ? null : row.GetInt32(7), row.GetString(8), Text(row, 9) is { } origin ? JsonSerializer.Deserialize<PassageOrigin>(origin) : null, Text(row, 10));

    private static string? Text(DbDataReader row, int at) => row.IsDBNull(at) ? null : row.GetString(at);

    /// <summary>A name of any length as a key of fixed length.</summary>
    private static string Key(string name) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static string? Origin(PassageOrigin? origin) => origin is null ? null : JsonSerializer.Serialize(origin, Sparse);

    /// <summary>Letters of any language as they are: escaped, Korean takes three times the room.</summary>
    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions Sparse = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>
    /// What makes a document's content: its text, how it is cut, where that comes from, what it is searched with besides, and what could not be read of it.
    /// Where all of it is a file's own text and nothing stands beside it, it has to stay as earlier versions made it, or every document would be loaded again.
    /// </summary>
    private static string Digest(DocumentDraft draft)
    {
        var cut = JsonSerializer.Serialize(draft.Passages.Select(p => new { p.Start, p.End, p.Page, p.Headings, p.Tokens }));
        var origins = draft.Passages.All(p => p is { Origin: null, SearchText: null }) ? "" : JsonSerializer.Serialize(draft.Passages.Select(p => new[] { Origin(p.Origin), p.SearchText }));
        return Rules.Hash(draft.Extraction.Text, cut + origins, $"{draft.Extraction.Reason}|{draft.Extraction.Detail}");
    }
}
