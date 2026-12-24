namespace Docent.Core;

/// <summary>The operations on documents. It takes what readers extracted; it does not know how files are read.</summary>
internal sealed class DocumentCore(IDocumentStore store, ISearchIndex index, IEmbedder embedder, InstanceLimits limits, LoaderTiming timing)
{
    private const int ListedNotCovered = 100;
    private readonly IndexLoader _loader = new(store.Items, index, embedder, timing);
    private readonly Splitter _splitter = new(limits.MaxPassageLength, embedder.Tokens);

    public IDocumentStore Store => store;

    public InstanceLimits Limits => limits;

    public TokenMeter? Tokens => embedder.Tokens;

    /// <summary>Checks a document and cuts it, without storing anything.</summary>
    /// <param name="collection">The collection it goes into.</param>
    /// <param name="name">Its name.</param>
    /// <param name="fromFolder">Whether it mirrors a file of the collection's folder.</param>
    /// <param name="file">The file it came from.</param>
    /// <param name="extraction">What was read.</param>
    /// <param name="attributes">Its attributes; null leaves those it has.</param>
    public DocumentDraft Draft(CollectionRow collection, string name, bool fromFolder, FileFacts file, Extraction extraction, IEnumerable<KeyValuePair<string, object>>? attributes)
    {
        Rules.DocumentName(name);
        return new DocumentDraft(name, fromFolder, file, extraction, _splitter.Split(extraction), attributes is null ? null : AttributesOf(collection, name, attributes));
    }

    /// <summary>Checks and normalizes attributes; a refusal names the document.</summary>
    public static string AttributesOf(CollectionRow collection, string name, IEnumerable<KeyValuePair<string, object>> attributes)
    {
        try
        {
            return Rules.ToJson(Rules.Attributes(collection, attributes, null));
        }
        catch (DocentException e)
        {
            throw DocentException.Invalid(e.Rule, $"Document '{name}': {e.Message}", e.Subject);
        }
    }

    public async Task<WrittenDocument> WriteAsync(CollectionRow collection, DocumentDraft draft, CancellationToken ct) =>
        await store.WriteAsync(collection.Uid, draft, ct).ConfigureAwait(false) ?? throw RecordCore.Missing(collection.Name);

    /// <summary>Loads documents into the index. An outage is reported for each, not thrown: the documents are stored.</summary>
    public async Task<IReadOnlyDictionary<string, string>> LoadAsync(CollectionRow collection, IReadOnlyCollection<string> ids, CancellationToken ct, Action<int>? embedded = null)
    {
        try
        {
            return await _loader.LoadAsync(collection.Uid, ids, ct, embedded).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.Unavailable)
        {
            return ids.ToDictionary(id => id, _ => e.Message, StringComparer.Ordinal);
        }
    }

    public Task<string?> CatchUpAsync(CancellationToken ct) => _loader.CatchUpAsync(ct);

    public Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct) => _loader.DeleteAsync(new ItemKey(ItemKind.Document, collection.Uid, id), ct);

    public async Task<bool> DeleteByNameAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        return await store.FindAsync(collection.Uid, name, ct).ConfigureAwait(false) is { } row && await DeleteAsync(collection, row.Id, ct).ConfigureAwait(false);
    }

    public async Task<DocumentSearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct)
    {
        Rules.Search(request, limits);
        var conditions = Rules.Conditions(collection, request);
        var among = request.Among is null ? null : await store.FindIdsAsync(collection.Uid, request.Among, ct).ConfigureAwait(false);
        var vector = await embedder.EmbedQueryAsync(request.Query, ct).ConfigureAwait(false);
        for (var depth = RecordCore.FirstDepth(limits); ; depth *= 4)
        {
            var legs = among is { Count: 0 } ? new Legs([], []) : await index.SearchAsync(ItemKind.Document, collection.Uid, request.Query, vector, conditions, among, depth, ct).ConfigureAwait(false);
            var exhausted = legs.Vector.Count < depth && legs.Keyword.Count < depth;
            var fused = Fusion.Fuse(legs, request.Query);

            // The index proposes, the store decides: what it proposes from earlier versions, from deleted documents and
            // from documents that cannot be read any more drops out here.
            var rows = new Dictionary<string, (PassageRow Passage, DocumentRow Document)>(StringComparer.Ordinal);
            foreach (var parts in fused.Select(c => c.Id).Chunk(500))
                foreach (var (part, passage, document) in await store.ReadVisibleAsync(collection.Uid, parts, ct).ConfigureAwait(false)) rows[part] = (passage, document);
            var hits = new List<PassageHit>();
            foreach (var candidate in fused)
            {
                if (!rows.TryGetValue(candidate.Id, out var row) || !Rules.Meets(Rules.FromJson(row.Document.Attributes), conditions)) continue;
                hits.Add(new PassageHit(Present(Present(collection, row.Document), row.Passage), candidate.Score));
            }

            if (hits.Count < request.Top && !exhausted && depth < RecordCore.MaxDepth) continue;
            var counts = await CountsAsync(collection, ct).ConfigureAwait(false);
            var notCovered = counts.NotCovered == 0 ? [] : await store.ListNotCoveredAsync(collection.Uid, ListedNotCovered, ct).ConfigureAwait(false);
            var reason = hits.Count > 0 ? EmptyReason.None
                : counts.Documents == 0 ? EmptyReason.EmptyCollection
                : counts.Searchable == 0 ? EmptyReason.NothingIndexed
                : conditions.All.Count > 0 || among is not null ? EmptyReason.NothingMeetsConditions
                : EmptyReason.NoCandidates;
            return new DocumentSearchResult([.. hits.Take(request.Top)], new DocumentSearchExplanation(
                legs.Vector.Count, legs.Keyword.Count, fused.Count, hits.Count, counts.Lagging, counts.NotCovered, [.. notCovered.Select(d => Present(collection, d))], counts.Folder, reason));
        }
    }

    public async Task<PassageWindow> ReadAsync(CollectionRow collection, PassageLocation location, int before, int after, CancellationToken ct)
    {
        if (before < 0 || after < 0 || before > limits.MaxResults || after > limits.MaxResults)
            throw DocentException.Invalid("invalid_window", $"'before' and 'after' must be 0 to {limits.MaxResults}.", before is < 0 || before > limits.MaxResults ? "before" : "after");
        if (await store.ReadTextAsync(collection.Uid, location.DocumentId, ct).ConfigureAwait(false) is not var (row, text))
            throw DocentException.Missing("document_not_found", "The document this location points into is not in this collection any more.", "location");
        if (row.State != DocumentRow.Readable)
            throw DocentException.Conflicting("document_not_readable", $"The document '{row.Name}' cannot be read now ({row.Reason}), so nothing is quoted from it.", "location");
        var rows = row.Version != location.Version ? [] : await store.ReadPassagesAsync(row.Id, row.Version, location.Number - before, location.Number + after, ct).ConfigureAwait(false);
        var position = rows.ToList().FindIndex(p => p.Ordinal == location.Number);
        if (position < 0)
            throw DocentException.Conflicting("location_outdated", $"The document '{row.Name}' has changed since this location was given. Search again.", "location");
        var document = Present(collection, row);
        return new PassageWindow([.. rows.Select(p => Present(document, p))], position, text[rows[0].Start..rows[^1].End]);
    }

    public async Task<IReadOnlyList<DocumentInfo>> ListAsync(CollectionRow collection, CancellationToken ct)
    {
        var rows = await store.ListAsync(collection.Uid, ct).ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => Present(collection, r))];
    }

    public async Task<StoredDocument?> GetAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        if (await store.FindAsync(collection.Uid, name, ct).ConfigureAwait(false) is not { } found || await store.ReadTextAsync(collection.Uid, found.Id, ct).ConfigureAwait(false) is not var (row, text)) return null;
        var document = Present(collection, row);
        if (row.State != DocumentRow.Readable) return new StoredDocument(document, "", []);
        var passages = await store.ReadPassagesAsync(row.Id, row.Version, 1, int.MaxValue, ct).ConfigureAwait(false);
        return new StoredDocument(document, text, [.. passages.Select(p => Present(document, p))]);
    }

    public async Task<DocumentCounts> CountsAsync(CollectionRow collection, CancellationToken ct) =>
        (await store.CountAsync(collection.Uid, ct).ConfigureAwait(false)).GetValueOrDefault(collection.Uid, DocumentCounts.None);

    public static DocumentInfo Present(CollectionRow collection, DocumentRow row) => new(
        row.Name, Rules.Typed(collection, Rules.FromJson(row.Attributes)), row.State == DocumentRow.Readable ? row.Passages : 0, row.Reason, row.Detail, row.Index,
        row.Version, row.File.Size, row.File.Hash, row.File.Reader, row.UpdatedAt);

    private static Passage Present(DocumentInfo document, PassageRow row) => new(
        document, row.Text, row.Page, row.Headings, row.Start, row.End, row.Tokens, new PassageLocation(row.DocumentId, row.Version, row.Ordinal));
}
