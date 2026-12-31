using Docent.Core;

namespace Docent.Remote;

/// <summary>
/// An instance behind a docent server. Rules are checked here first, by the same code the server runs, so that a wrong
/// request is refused in the same words and without a round trip.
/// </summary>
internal sealed class RemoteInstance(Http http, InstanceBody about) : IDocentInstance
{
    /// <summary>How long one request waits for a file to be done, in seconds: less than what proxies take for a dead connection.</summary>
    private const int LongestWait = 25;

    public static async Task<IDocentInstance> OpenAsync(RemoteConnection connection, CancellationToken ct)
    {
        var http = new Http(connection);
        try
        {
            // Other servers answer in JSON too.
            var about = await http.SendAsync<InstanceBody>(HttpMethod.Get, "v1", null, null, ct).ConfigureAwait(false);
            return about is { Version: not null, Namespace: not null, Store: not null, EmbeddingSpace: not null, Limits: not null } ? new RemoteInstance(http, about) : throw http.NotDocent();
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public EmbeddingSpace Space => about.EmbeddingSpace;

    public InstanceLimits Limits => about.Limits;

    public int? MaxPassageTokens => about.MaxPassageTokens;

    public string OwnNamespace => about.Namespace;

    public void CheckNamespace(string key)
    {
        if (key != about.Namespace)
            throw DocentException.Forbidden("other_namespace", $"The key of this connection belongs to the namespace '{about.Namespace}' and opens no other one. Connect with a key of the namespace you mean.", "namespace");
    }

    public async Task<InstanceDescription> DescribeAsync(CancellationToken ct) =>
        new(http.Address.AbsoluteUri.TrimEnd('/'), about.Store, about.Format, about.EmbeddingSpace, await ListCollectionsAsync(about.Namespace, ct).ConfigureAwait(false));

    public Task<SyncStatus> SyncStatusAsync(CollectionRow? collection, CancellationToken ct) =>
        http.SendAsync<SyncStatus>(HttpMethod.Get, collection is null ? "v1/sync" : Path(collection) + "/sync", null, collection?.Uid, ct);

    public Task<ReconcileResult> ReconcileAsync(CancellationToken ct) => http.SendAsync<ReconcileResult>(HttpMethod.Post, "v1/sync", null, null, ct);

    public async Task<(CollectionRow Row, bool Created)> EnsureAsync(string ns, string name, string? description, IReadOnlyList<AttributeDefinition> attributes, CancellationToken ct)
    {
        Rules.CollectionName(name);
        Rules.Dictionary(attributes);
        var body = await http.SendAsync<CollectionBody>(HttpMethod.Put, Path(name), new DeclareBody(description, attributes), null, ct).ConfigureAwait(false);
        return (body.ToRow(ns), body.Created == true);
    }

    public async Task<CollectionRow> GetCollectionAsync(string ns, string name, CancellationToken ct)
    {
        Rules.CollectionName(name);
        return (await http.SendAsync<CollectionBody>(HttpMethod.Get, Path(name), null, null, ct).ConfigureAwait(false)).ToRow(ns);
    }

    public async Task<IReadOnlyList<CollectionInfo>> ListCollectionsAsync(string ns, CancellationToken ct)
    {
        var body = await http.SendAsync<CollectionsBody>(HttpMethod.Get, "v1/collections", null, null, ct).ConfigureAwait(false);
        return [.. body.Collections.Select(c => CollectionInfo.From(c.ToRow(ns), new RecordCounts(c.Records, c.LaggingRecords), c.Documents))];
    }

    public Task DeleteCollectionAsync(string ns, string name, string? confirm, CancellationToken ct)
    {
        Rules.Confirmation(name, confirm);
        return http.SendOrNullAsync<object>(HttpMethod.Delete, $"{Path(name)}?confirm={Uri.EscapeDataString(name)}", null, null, ct);
    }

    public async Task<IReadOnlyList<PutResult>> PutAsync(CollectionRow collection, IReadOnlyList<DocentRecord> records, CancellationToken ct)
    {
        var drafts = Rules.Records(collection, records, Limits);
        if (drafts.Length == 0) return [];
        var body = new RecordsBody([.. drafts.Select(d => new RecordBody(d.Id, d.Text, Wire.Values(collection, Rules.FromJson(d.Attributes)), d.Anchor is null ? null : new RawJson(d.Anchor), d.SearchText))]);
        return (await http.SendAsync<PutResultsBody>(HttpMethod.Post, Path(collection) + "/records", body, collection.Uid, ct).ConfigureAwait(false)).Results;
    }

    public async Task<StoredRecord?> GetAsync(CollectionRow collection, string id, CancellationToken ct)
    {
        Rules.RecordId(id);
        return (await FindAsync<StoredRecordBody>("record_not_found", HttpMethod.Get, $"{Path(collection)}/records/{Uri.EscapeDataString(id)}", collection, ct).ConfigureAwait(false))?.ToRecord(collection);
    }

    public async Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct)
    {
        Rules.RecordId(id);
        return await RemoveAsync("record_not_found", $"{Path(collection)}/records/{Uri.EscapeDataString(id)}", collection, ct).ConfigureAwait(false);
    }

    public async Task<SearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct)
    {
        var body = await http.SendAsync<RecordHitsBody>(HttpMethod.Post, Path(collection) + "/records/search", Body(collection, request), collection.Uid, ct).ConfigureAwait(false);
        return new SearchResult([.. body.Hits.Select(h => new SearchHit(h.ToRecord(collection), h.Score ?? 0) { RerankScore = h.RerankScore })], body.Explanation);
    }

    public async Task<DocumentChange> PutDocumentAsync(CollectionRow collection, string name, byte[] content, IDictionary<string, object>? attributes, CancellationToken ct)
    {
        Rules.DocumentName(name);
        var normalized = Rules.FromJson(Rules.DocumentAttributes(collection, name, attributes ?? new Dictionary<string, object>()));
        using var file = Http.File(content, normalized.Count == 0 ? null : Wire.Values(collection, normalized));
        var upload = (await http.SendOrNullAsync<UploadBody>(HttpMethod.Put, $"{DocumentPath(collection, name)}?wait={LongestWait}", file, collection.Uid, ct).ConfigureAwait(false))!;

        // The server has it now, whatever happens here. This only waits to hear what came of it.
        while (upload.Outcome is null)
            upload = await http.SendAsync<UploadBody>(HttpMethod.Get, $"{Path(collection)}/uploads/{upload.Upload}?wait={LongestWait}", null, collection.Uid, ct).ConfigureAwait(false);
        return new DocumentChange(upload.Outcome.Value, upload.Document!.ToInfo(collection), null, upload.Problem);
    }

    public async Task<StoredDocument?> GetDocumentAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        var body = await FindAsync<StoredDocumentBody>("document_not_found", HttpMethod.Get, DocumentPath(collection, name) + "?include=text", collection, ct).ConfigureAwait(false);
        return body is null ? null : new StoredDocument(body.Document.ToInfo(collection), body.Text, [.. body.Passages.Select(p => p.ToPassage(collection))]);
    }

    public Task<bool> DeleteDocumentAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        return RemoveAsync("document_not_found", DocumentPath(collection, name), collection, ct);
    }

    public async Task<IReadOnlyList<DocumentInfo>> ListDocumentsAsync(CollectionRow collection, CancellationToken ct)
    {
        var body = await http.SendAsync<DocumentsBody>(HttpMethod.Get, Path(collection) + "/documents", null, collection.Uid, ct).ConfigureAwait(false);
        return [.. body.Documents.Where(d => d.IsStored()).Select(d => d.ToInfo(collection))];
    }

    public async Task<DocumentCounts> CountDocumentsAsync(CollectionRow collection, CancellationToken ct) =>
        (await http.SendAsync<CollectionBody>(HttpMethod.Get, Path(collection), null, collection.Uid, ct).ConfigureAwait(false)).Documents;

    public async Task<DocumentSearchResult> SearchDocumentsAsync(CollectionRow collection, SearchRequest request, CancellationToken ct)
    {
        var body = await http.SendAsync<PassageHitsBody>(HttpMethod.Post, Path(collection) + "/documents/search", Body(collection, request), collection.Uid, ct).ConfigureAwait(false);
        return new DocumentSearchResult([.. body.Passages.Select(p => new PassageHit(p.ToPassage(collection), p.Score ?? 0) { RerankScore = p.RerankScore })], body.Explanation.ToExplanation(collection));
    }

    public async Task<PassageWindow> ReadPassageAsync(CollectionRow collection, PassageLocation location, int before, int after, CancellationToken ct)
    {
        var body = await http.SendAsync<WindowBody>(HttpMethod.Get, $"{Path(collection)}/passages/{Uri.EscapeDataString(location.ToString())}?before={before}&after={after}", null, collection.Uid, ct).ConfigureAwait(false);
        return new PassageWindow([.. body.Passages.Select(p => p.ToPassage(collection))], body.Position, body.Text);
    }

    public async Task<DocumentTables> ListTablesAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        var body = await http.SendAsync<TablesBody>(HttpMethod.Get, TablesPath(collection, name), null, collection.Uid, ct).ConfigureAwait(false);
        return new DocumentTables(body.Document.ToInfo(collection), body.Tables);
    }

    public async Task<TableAnswer> QueryTablesAsync(CollectionRow collection, string name, string sql, CancellationToken ct)
    {
        Rules.ListedName(name);
        var body = await http.SendAsync<TableAnswerBody>(HttpMethod.Post, TablesPath(collection, name), new TableQueryBody(sql), collection.Uid, ct).ConfigureAwait(false);
        return new TableAnswer(body.Document.ToInfo(collection), body.Columns, body.Rows, body.IsMore, body.MadeFrom, body.TotalRows);
    }

    public async Task<IFolderTarget> FolderTargetAsync(CollectionRow collection, CancellationToken ct)
    {
        var target = new RemoteFolderTarget(http, collection, Path(collection) + "/folder/");
        await target.LookAsync(ct).ConfigureAwait(false);
        return target;
    }

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string Path(string collection) => "v1/collections/" + Uri.EscapeDataString(collection);

    private static string Path(CollectionRow collection) => Path(collection.Name);

    private static string DocumentPath(CollectionRow collection, string name) => $"{Path(collection)}/documents/{Uri.EscapeDataString(name)}";

    private static string TablesPath(CollectionRow collection, string name) => $"{Path(collection)}/tables/{Uri.EscapeDataString(name)}";

    private SearchBody Body(CollectionRow collection, SearchRequest request)
    {
        Rules.Search(request, Limits);
        _ = Rules.Conditions(collection, request);
        return new SearchBody(request.Query, request.Top,
            Wire.Values(collection, Rules.Wanted(collection, request.Where)), Wire.Values(collection, Rules.Wanted(collection, request.WhereAny)), request.Among);
    }

    /// <summary>Gets something that need not be there; that the collection is gone is a refusal all the same.</summary>
    private async Task<T?> FindAsync<T>(string absent, HttpMethod method, string path, CollectionRow collection, CancellationToken ct)
        where T : class
    {
        try
        {
            return await http.SendOrNullAsync<T>(method, path, null, collection.Uid, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Rule == absent)
        {
            return null;
        }
    }

    private async Task<bool> RemoveAsync(string absent, string path, CollectionRow collection, CancellationToken ct)
    {
        try
        {
            await http.SendOrNullAsync<object>(HttpMethod.Delete, path, null, collection.Uid, ct).ConfigureAwait(false);
            return true;
        }
        catch (DocentException e) when (e.Rule == absent)
        {
            return false;
        }
    }
}
