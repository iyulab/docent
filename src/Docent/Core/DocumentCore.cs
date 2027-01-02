namespace Docent.Core;

/// <summary>The operations on documents. It takes what readers extracted; it does not know how files are read.</summary>
internal sealed class DocumentCore(IDocumentStore store, ISearchIndex index, IEmbedder embedder, InstanceLimits limits, LoaderTiming timing, IReranker? reranker)
{
    private const int ListedNotCovered = 100;
    private readonly IndexLoader _loader = new(store.Items, index, embedder, timing);
    private readonly Splitter _splitter = new(limits.MaxPassageLength, embedder.Tokens);

    public IDocumentStore Store => store;

    public InstanceLimits Limits => limits;

    public TokenMeter? Tokens => embedder.Tokens;

    /// <summary>Checks a document and cuts it, without storing anything.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="fromFolder">Whether it mirrors a file of the collection's folder.</param>
    /// <param name="file">The file it came from.</param>
    /// <param name="extraction">What was read.</param>
    /// <param name="attributes">Its attributes, normalized; null leaves those it has.</param>
    public DocumentDraft Draft(string name, bool fromFolder, FileFacts file, Extraction extraction, string? attributes)
    {
        Rules.DocumentName(name);
        return new DocumentDraft(name, fromFolder, file, extraction, _splitter.Split(extraction), attributes);
    }

    public async Task<WrittenDocument> WriteAsync(CollectionRow collection, DocumentDraft draft, CancellationToken ct) =>
        await store.WriteAsync(collection.Uid, draft, ct).ConfigureAwait(false) ?? throw Rules.MissingCollection(collection.Name);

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

    public Task<string?> CatchUpAsync(CancellationToken ct, Func<string, bool>? isLeft = null) => _loader.CatchUpAsync(ct, isLeft);

    public Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct) => _loader.DeleteAsync(new ItemKey(ItemKind.Document, collection.Uid, id), ct);

    public async Task<bool> DeleteByNameAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        return await store.FindAsync(collection.Uid, name, ct).ConfigureAwait(false) is { } row && await DeleteAsync(collection, row.Id, ct).ConfigureAwait(false);
    }

    public async Task<DocumentSearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct)
    {
        var found = await SearchAsync([collection], request, ct).ConfigureAwait(false);
        var counts = found.Counts[0];
        return new DocumentSearchResult([.. found.Hits.Select(h => h.Hit)], new DocumentSearchExplanation(
            found.VectorCandidates, found.KeywordCandidates, found.Candidates, found.Accepted, counts.Lagging, counts.NotCovered, [.. found.NotCovered.Select(d => d.Document)], counts.Folder, found.EmptyReason) { Rerank = found.Rerank });
    }

    /// <summary>
    /// Searches collections as if they were one. The legs of all of them are put together before they are fused, so that a
    /// passage's score does not depend on which others share its collection.
    /// </summary>
    public async Task<FoundPassages> SearchAsync(IReadOnlyList<CollectionRow> collections, SearchRequest request, CancellationToken ct)
    {
        Rules.Search(request, limits);
        var scopes = new List<(CollectionRow Collection, SearchConditions Conditions, IReadOnlyCollection<string>? Among)>();
        foreach (var collection in collections)
            scopes.Add((collection, Rules.Conditions(collection, request), request.Among is null ? null : await store.FindIdsAsync(collection.Uid, request.Among, ct).ConfigureAwait(false)));
        var vector = await embedder.EmbedQueryAsync(request.Query, ct).ConfigureAwait(false);
        for (var depth = RecordCore.FirstDepth(limits); ; depth *= 4)
        {
            var parts = new List<Legs>();
            foreach (var (collection, conditions, among) in scopes)
                if (among is not { Count: 0 }) parts.Add(await index.SearchAsync(ItemKind.Document, collection.Uid, request.Query, vector, conditions, among, depth, ct).ConfigureAwait(false));
            var exhausted = parts.All(p => p.Vector.Count < depth && p.Keyword.Count < depth);
            var legs = parts.Count == 1 ? parts[0] : new Legs(Best(parts.SelectMany(p => p.Vector), depth), Best(parts.SelectMany(p => p.Keyword), depth));
            var fused = Fusion.Fuse(legs, request.Query);

            // The index proposes, the store decides: what it proposes from earlier versions, from deleted documents and
            // from documents that cannot be read any more drops out here.
            var rows = new Dictionary<string, FoundPassage>(StringComparer.Ordinal);
            foreach (var (collection, conditions, _) in scopes)
            {
                foreach (var ids in fused.Select(c => c.Id).Where(id => !rows.ContainsKey(id)).Chunk(500))
                    foreach (var (part, passage, document) in await store.ReadVisibleAsync(collection.Uid, ids, ct).ConfigureAwait(false))
                        if (Rules.Meets(Rules.FromJson(document.Attributes), conditions)) rows[part] = new FoundPassage(collection, new PassageHit(Present(document.Present(collection), passage), 0), passage.SearchText);
            }

            var hits = fused.Where(c => rows.ContainsKey(c.Id)).Select(c => rows[c.Id] with { Hit = rows[c.Id].Hit with { Score = c.Score } }).ToList();
            if (hits.Count < request.Top && !exhausted && depth < RecordCore.MaxDepth) continue;
            var counts = new List<DocumentCounts>();
            var notCovered = new List<(CollectionRow, DocumentInfo)>();
            foreach (var (collection, _, _) in scopes)
            {
                counts.Add(await CountsAsync(collection, ct).ConfigureAwait(false));
                if (counts[^1].NotCovered > 0 && notCovered.Count < ListedNotCovered)
                    notCovered.AddRange((await store.ListNotCoveredAsync(collection.Uid, ListedNotCovered - notCovered.Count, ct).ConfigureAwait(false)).Select(d => (collection, d.Present(collection))));
            }

            var reason = hits.Count > 0 ? EmptyReason.None
                : counts.All(c => c.Documents == 0) ? EmptyReason.EmptyCollection
                : counts.All(c => c.Searchable == 0) ? EmptyReason.NothingIndexed
                : scopes.Any(s => s.Conditions.All.Count > 0) || request.Among is not null ? EmptyReason.NothingMeetsConditions
                : EmptyReason.NoCandidates;
            hits = NamedRowsFirst(hits, request.Query);

            // The name goes with the text: which of several like documents is meant, such as the reports of each quarter, is often said nowhere else.
            var (ordered, rerank) = await Reranking.OrderAsync(reranker, request.Query, hits, h => $"{h.Hit.Passage.Document.Name}\n{(string.IsNullOrEmpty(h.SearchText) ? "" : h.SearchText + "\n")}{h.Hit.Passage.Text}", (h, score) => h with { Hit = h.Hit with { RerankScore = score } }, h => h.Named, ct).ConfigureAwait(false);
            return new FoundPassages([.. ordered.Take(request.Top)], legs.Vector.Count, legs.Keyword.Count, fused.Count, hits.Count, counts, notCovered, reason, rerank);
        }

        // «Which room is 본관-2 in» asks for the row with that cell. The engine weighs the parts of a code one by one, and the
        // rows of a sheet are alike, so the row can stand far behind. In running text a code is often only a subject, so
        // nothing of this holds there; nor when so many rows have the cell that it tells none apart.
        static List<FoundPassage> NamedRowsFirst(List<FoundPassage> hits, string query)
        {
            var named = Fusion.Asked(query).Select(code => hits.Where(h => HasCell(h.Hit.Passage, code)).ToList()).Where(rows => rows.Count <= Fusion.Few).SelectMany(rows => rows).ToHashSet(ReferenceEqualityComparer.Instance);
            return named.Count == 0 ? hits : [.. hits.Where(named.Contains).Select(h => h with { Named = true }), .. hits.Where(h => !named.Contains(h))];
        }

        static bool HasCell(Passage passage, string code) => passage.Sheet is not null
            && passage.Text.Split('\n').Any(row => row.Split(" | ").Any(cell => cell.AsSpan().Trim().Equals(code, StringComparison.OrdinalIgnoreCase)));

        static IReadOnlyList<Candidate> Best(IEnumerable<Candidate> candidates, int depth) => [.. candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Id, StringComparer.Ordinal).Take(depth)];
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
        var document = row.Present(collection);
        return new PassageWindow([.. rows.Select(p => Present(document, p))], position, text[rows[0].Start..rows[^1].End]);
    }

    public async Task<IReadOnlyList<DocumentInfo>> ListAsync(CollectionRow collection, CancellationToken ct)
    {
        var rows = await store.ListAsync(collection.Uid, ct).ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => r.Present(collection))];
    }

    public async Task<StoredDocument?> GetAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        if (await store.FindAsync(collection.Uid, name, ct).ConfigureAwait(false) is not { } found || await store.ReadTextAsync(collection.Uid, found.Id, ct).ConfigureAwait(false) is not var (row, text)) return null;
        var document = row.Present(collection);
        if (row.State != DocumentRow.Readable) return new StoredDocument(document, "", []);
        var passages = await store.ReadPassagesAsync(row.Id, row.Version, 1, int.MaxValue, ct).ConfigureAwait(false);
        return new StoredDocument(document, text, [.. passages.Select(p => Present(document, p))]);
    }

    /// <summary>The tables of a workbook, to be asked.</summary>
    public async Task<(DocumentInfo Document, IReadOnlyList<DataTable> Tables)> TablesAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        var row = await store.FindAsync(collection.Uid, name, ct).ConfigureAwait(false) ?? throw DocentException.Missing("document_not_found", "There is no such document in this collection.", "name");
        if (row.State != DocumentRow.Readable) throw DocentException.Conflicting("document_not_readable", $"The document '{row.Name}' cannot be read now ({row.Reason}), so its tables cannot be asked.", "name");
        if (await store.ReadTablesAsync(collection.Uid, row.Id, ct).ConfigureAwait(false) is { } tables) return (row.Present(collection), tables);
        throw DocentException.Conflicting("no_tables", $"The document '{row.Name}' {(await IsSheetAsync(row, ct).ConfigureAwait(false)
            ? "has no tables to ask: an earlier version read it, or it has no rows below its headers. Put the file again, or synchronize its folder."
            : "is no workbook, so it has no tables to ask. Its text can be searched and read.")}", "name");
    }

    /// <summary>Whether a document is a workbook. One that an earlier version read has passages with cells, and no tables yet.</summary>
    public async Task<bool> IsSheetAsync(DocumentRow document, CancellationToken ct) =>
        await store.ReadPassagesAsync(document.Id, document.Version, 1, 1, ct).ConfigureAwait(false) is [{ Origin.Cells: not null }];

    public async Task<DocumentCounts> CountsAsync(CollectionRow collection, CancellationToken ct) =>
        (await store.CountAsync(collection.Uid, ct).ConfigureAwait(false)).GetValueOrDefault(collection.Uid, DocumentCounts.None);

    public static Passage Present(DocumentInfo document, PassageRow row)
    {
        var origin = row.Origin ?? new PassageOrigin();
        return new Passage(document, row.Text, origin.IsSlide ? null : row.Page, row.Headings, row.Start, row.End, row.Tokens, new PassageLocation(row.DocumentId, row.Version, row.Ordinal))
        {
            ReadBy = origin.ReadBy, Slide = origin.IsSlide ? row.Page : null, Sheet = origin.Sheet, Cells = origin.Cells, ColumnHeaders = origin.ColumnHeaders, HeaderCells = origin.HeaderCells,
            CoveredCells = origin.CoveredCells ?? [], MaybeContinuedCells = origin.MaybeContinuedCells ?? [],
            Part = origin.IsComment ? PassagePart.Comment : origin.IsNotes ? PassagePart.SpeakerNotes : PassagePart.Body,
        };
    }
}
