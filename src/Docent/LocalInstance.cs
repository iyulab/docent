using System.Security.Cryptography;
using Docent.Core;
using Docent.Storage;

namespace Docent;

/// <summary>Opens instances inside the process for <see cref="DocentClient.OpenAsync"/>.</summary>
internal sealed class LocalEngine : IEngine
{
    public async Task<IDocentInstance> OpenAsync(string connectionString, CancellationToken ct) =>
        new LocalInstance(await InstanceOpener.OpenAsync(ConnectionInfo.Parse(connectionString), ct).ConfigureAwait(false));
}

/// <summary>An instance that runs inside this process.</summary>
internal sealed class LocalInstance(RecordCore core) : IDocentInstance
{
    internal const string FilesPackage = "Docent.Files";

    private readonly Lazy<DocumentReading?> _files = new(() => Satellite.Find<IFileReading>(FilesPackage) is { } files ? new DocumentReading(files, core.Pages) : null);

    public RecordCore Core => core;

    public EmbeddingSpace Space => core.Facts.Space;

    public InstanceLimits Limits => core.Facts.Limits;

    public int? MaxPassageTokens => core.Documents.Tokens?.Limit;

    public string OwnNamespace => DocentClient.DefaultNamespace;

    public void CheckNamespace(string key)
    {
        // Every namespace is open to a program that holds the store.
    }

    public async Task<InstanceDescription> DescribeAsync(CancellationToken ct) =>
        new(core.Store.Location, core.Store.Kind, core.Facts.Format, core.Facts.Space, await ListAsync(null, ct).ConfigureAwait(false));

    public Task<SyncStatus> SyncStatusAsync(CollectionRow? collection, CancellationToken ct) => core.SyncStatusAsync(collection, ct);

    public Task<ReconcileResult> ReconcileAsync(CancellationToken ct) => core.ReconcileAsync(ct);

    public Task<(CollectionRow Row, bool Created)> EnsureAsync(string ns, string name, string? description, IReadOnlyList<AttributeDefinition> attributes, CancellationToken ct) =>
        core.EnsureAsync(ns, name, description, attributes, ct);

    public async Task<CollectionRow> GetCollectionAsync(string ns, string name, CancellationToken ct)
    {
        Rules.CollectionName(name);
        return await core.Store.FindCollectionAsync(ns, name, ct).ConfigureAwait(false) ?? throw Rules.MissingCollection(name);
    }

    public Task<IReadOnlyList<CollectionInfo>> ListCollectionsAsync(string ns, CancellationToken ct) => ListAsync(ns, ct);

    public Task DeleteCollectionAsync(string ns, string name, string? confirm, CancellationToken ct) => core.DeleteCollectionAsync(ns, name, confirm, ct);

    public Task<IReadOnlyList<PutResult>> PutAsync(CollectionRow collection, IReadOnlyList<DocentRecord> records, CancellationToken ct) => core.PutAsync(collection, records, ct);

    public Task<StoredRecord?> GetAsync(CollectionRow collection, string id, CancellationToken ct) => core.GetAsync(collection, id, ct);

    public Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct) => core.DeleteAsync(collection, id, ct);

    public Task<SearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct) => core.SearchAsync(collection, request, ct);

    public async Task<DocumentChange> PutDocumentAsync(CollectionRow collection, string name, byte[] content, IDictionary<string, object>? attributes, CancellationToken ct)
    {
        // Rules first: what is refused is not read.
        Rules.DocumentName(name);
        var normalized = Rules.DocumentAttributes(collection, name, attributes ?? new Dictionary<string, object>());
        var documents = core.Documents;
        var written = await StoreFileAsync(collection, name, content, await ReadFileAsync(collection, name, content, ct).ConfigureAwait(false), normalized, ct).ConfigureAwait(false);
        var problems = written.IndexedVersion == written.Version ? null : await documents.LoadAsync(collection, [written.Id], ct).ConfigureAwait(false);
        var row = await documents.Store.GetAsync(collection.Uid, written.Id, ct).ConfigureAwait(false)
            ?? throw DocentException.NotAvailable("document_changed", $"The document '{name}' was deleted while it was being stored. Store it again.", subject: name);
        return new DocumentChange(FolderSync.OutcomeOf(written.Outcome), row.Present(collection), null, problems?.GetValueOrDefault(written.Id));
    }

    /// <summary>Takes the text out of a file.</summary>
    public async Task<Extraction> ReadFileAsync(CollectionRow collection, string name, byte[] content, CancellationToken ct, IFileApart? apart = null) =>
        (await Files().ReadAsync(collection.Uid, name, HashOf(content), content, ct, apart).ConfigureAwait(false)).Extraction;

    /// <summary>Stores what was read of a file that was put by itself. It is not in the index yet.</summary>
    public Task<WrittenDocument> StoreFileAsync(CollectionRow collection, string name, byte[] content, Extraction extraction, string attributes, CancellationToken ct)
    {
        var file = new FileFacts(HashOf(content), content.LongLength, 0, Files().ReaderFor(name).Version);
        return core.Documents.WriteAsync(collection, core.Documents.Draft(name, false, file, extraction, attributes), ct);
    }

    // A collection that is gone has no documents either, so what comes back empty is looked at once more: an old handle
    // is refused, whatever is asked of it.
    public async Task<StoredDocument?> GetDocumentAsync(CollectionRow collection, string name, CancellationToken ct) =>
        await StillThereAsync(collection, await core.Documents.GetAsync(collection, name, ct).ConfigureAwait(false), found => found is null, ct).ConfigureAwait(false);

    public async Task<bool> DeleteDocumentAsync(CollectionRow collection, string name, CancellationToken ct) =>
        await StillThereAsync(collection, await core.Documents.DeleteByNameAsync(collection, name, ct).ConfigureAwait(false), deleted => !deleted, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DocumentInfo>> ListDocumentsAsync(CollectionRow collection, CancellationToken ct) =>
        await StillThereAsync(collection, await core.Documents.ListAsync(collection, ct).ConfigureAwait(false), list => list.Count == 0, ct).ConfigureAwait(false);

    public async Task<DocumentCounts> CountDocumentsAsync(CollectionRow collection, CancellationToken ct) =>
        await StillThereAsync(collection, await core.Documents.CountsAsync(collection, ct).ConfigureAwait(false), counts => counts.Documents == 0, ct).ConfigureAwait(false);

    public async Task<DocumentSearchResult> SearchDocumentsAsync(CollectionRow collection, SearchRequest request, CancellationToken ct) =>
        await StillThereAsync(collection, await core.Documents.SearchAsync(collection, request, ct).ConfigureAwait(false), found => found.Hits.Count == 0, ct).ConfigureAwait(false);

    public async Task<PassageWindow> ReadPassageAsync(CollectionRow collection, PassageLocation location, int before, int after, CancellationToken ct)
    {
        try
        {
            return await core.Documents.ReadAsync(collection, location, before, after, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.NotFound)
        {
            await core.RequireAsync(collection, ct).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<DocumentTables> ListTablesAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        var (document, tables) = await TablesAsync(collection, name, ct).ConfigureAwait(false);
        return new DocumentTables(document, [.. tables.Select(t => new DocumentTable(t.Name, t.Sheet, t.Rows.Count, [.. t.Columns.Select(t.Present)], t.ColumnsLeftOut))]);
    }

    public async Task<TableAnswer> QueryTablesAsync(CollectionRow collection, string name, string sql, CancellationToken ct)
    {
        var (document, tables) = await TablesAsync(collection, name, ct).ConfigureAwait(false);
        try
        {
            var answer = await TableQuery.RunAsync(tables, sql, TableQuery.MostTime, ct).ConfigureAwait(false);
            return new TableAnswer(document, answer.Columns, answer.Rows, answer.IsMore,
                [.. answer.Used.Select(u => new TableSource(u.Table.Name, u.Table.Sheet, [.. u.Columns.Select(u.Table.Present)], u.Rows is { } rows ? RowRange.Of(rows) : null, u.Rows?.Count))], answer.TotalRows);
        }
        catch (QueryException e)
        {
            throw DocentException.Invalid(e.Rule, e.Message, "sql");
        }
    }

    public async Task<IFolderTarget> FolderTargetAsync(CollectionRow collection, CancellationToken ct)
    {
        await core.RequireAsync(collection, ct).ConfigureAwait(false);
        return new LocalFolderTarget(core.Documents, Files(), collection);
    }

    public ValueTask DisposeAsync() => core.DisposeAsync();

    private async Task<(DocumentInfo Document, IReadOnlyList<DataTable> Tables)> TablesAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        try
        {
            return await core.Documents.TablesAsync(collection, name, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.NotFound)
        {
            await core.RequireAsync(collection, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<T> StillThereAsync<T>(CollectionRow collection, T result, Func<T, bool> isEmpty, CancellationToken ct)
    {
        if (isEmpty(result)) await core.RequireAsync(collection, ct).ConfigureAwait(false);
        return result;
    }

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private DocumentReading Files() => _files.Value ?? throw DocentException.Conflicting("missing_package",
        $"Reading files inside this process needs the package {FilesPackage}, which is not part of this application. Add it, or connect to a server.", FilesPackage);

    private async Task<IReadOnlyList<CollectionInfo>> ListAsync(string? ns, CancellationToken ct)
    {
        var rows = await core.Store.ListCollectionsAsync(ns, ct).ConfigureAwait(false);
        var records = await core.Store.CountCollectionsAsync(ns, ct).ConfigureAwait(false);
        var documents = await core.Store.Documents.CountAsync(null, ct).ConfigureAwait(false);
        return [.. rows.Select(r => CollectionInfo.From(r, records.GetValueOrDefault(r.Uid), documents.GetValueOrDefault(r.Uid)))];
    }
}
