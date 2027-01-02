namespace Docent.Core;

/// <summary>The operations of an open instance. It knows the store, the index and the model only by their contracts.</summary>
internal sealed class RecordCore(IRecordStore store, ISearchIndex index, IEmbedder embedder, InstanceFacts facts, IReranker? reranker = null, LoaderTiming? timing = null, PictureReading? pages = null) : IAsyncDisposable
{
    internal const int MaxDepth = 3200;

    /// <summary>
    /// How far each leg is read. It follows from the most results the instance gives, not from how many this search
    /// asks for: the fused order depends on how far the legs were read, and asking for more must not reorder the
    /// results a smaller request gets. The legs are read further only when the store drops so many candidates that
    /// the request cannot be filled.
    /// </summary>
    internal static int FirstDepth(InstanceLimits limits) => Math.Clamp(limits.MaxResults * 4, 50, MaxDepth);
    private const int MaxLaggingChecked = 1000;
    private readonly IndexLoader _loader = new(store.Records, index, embedder, timing ?? LoaderTiming.Default);

    public DocumentCore Documents { get; } = new(store.Documents, index, embedder, facts.Limits, timing ?? LoaderTiming.Default, reranker);

    /// <summary>What reads the pages that are pictures; null when nothing does.</summary>
    public PictureReading? Pages => pages;

    public IRecordStore Store => store;

    public InstanceFacts Facts => facts;

    public async Task<(CollectionRow Row, bool Created)> EnsureAsync(string ns, string name, string? description, IReadOnlyList<AttributeDefinition> attributes, CancellationToken ct)
    {
        Rules.CollectionName(name);
        Rules.Dictionary(attributes);
        var wanted = new CollectionRow(Guid.NewGuid().ToString("N"), ns, name, description, attributes, DateTimeOffset.UtcNow);
        var (row, created) = await store.EnsureCollectionAsync(wanted, ct).ConfigureAwait(false);
        if (!created && !row.Attributes.ToHashSet().SetEquals(attributes))
            throw DocentException.Conflicting("collection_declared_differently",
                $"The collection '{name}' already exists with other attributes.\nExisting: {List(row.Attributes)}\nDeclared: {List(attributes)}\nUse the existing declaration, or another name.", name);
        return (row, created);
    }

    public async Task DeleteCollectionAsync(string ns, string name, string? confirm, CancellationToken ct)
    {
        Rules.Confirmation(name, confirm);
        var row = await store.FindCollectionAsync(ns, name, ct).ConfigureAwait(false) ?? throw Rules.MissingCollection(name);
        if (!await store.DeleteCollectionAsync(row.Uid, ct).ConfigureAwait(false)) throw Rules.MissingCollection(name);
        try
        {
            await PurgeAsync(row.Uid, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.Unavailable)
        {
            // The collection is gone for everybody. What is left in the index belongs to no collection, shows up as a
            // pending purge, and is removed by the next reconciliation.
        }
    }

    public async Task<IReadOnlyList<PutResult>> PutAsync(CollectionRow collection, IReadOnlyList<DocentRecord> records, CancellationToken ct)
    {
        var drafts = Rules.Records(collection, records, facts.Limits);
        if (drafts.Length == 0) return [];
        var written = await store.WriteAsync(collection.Uid, drafts, ct).ConfigureAwait(false) ?? throw Rules.MissingCollection(collection.Name);

        // The records are safe from here on: whatever happens to the index is reported, not thrown.
        IReadOnlyDictionary<string, string> problems;
        var behind = written.Where(w => w.IndexedVersion != w.Version).Select(w => w.Id).ToArray();
        try
        {
            problems = await _loader.LoadAsync(collection.Uid, behind, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.Unavailable)
        {
            problems = behind.ToDictionary(id => id, _ => e.Message, StringComparer.Ordinal);
        }

        return [.. written.Select(w => problems.TryGetValue(w.Id, out var problem)
            ? new PutResult(w.Id, w.Version, w.Outcome, w.IndexedVersion == 0 ? IndexState.NotIndexed : IndexState.Lagging, problem)
            : new PutResult(w.Id, w.Version, w.Outcome, IndexState.Current))];
    }

    public async Task<StoredRecord?> GetAsync(CollectionRow collection, string id, CancellationToken ct)
    {
        Rules.RecordId(id);
        var row = (await store.ReadAsync(collection.Uid, [id], ct).ConfigureAwait(false)).SingleOrDefault();
        if (row is not null) return Present(collection, row, Rules.FromJson(row.Attributes));
        _ = await LaggingAsync(collection, ct).ConfigureAwait(false);
        return null;
    }

    public async Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct)
    {
        Rules.RecordId(id);
        _ = await LaggingAsync(collection, ct).ConfigureAwait(false);
        return await _loader.DeleteAsync(new ItemKey(ItemKind.Record, collection.Uid, id), ct).ConfigureAwait(false);
    }

    public async Task<SearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct)
    {
        Rules.Search(request, facts.Limits);
        var conditions = Rules.Conditions(collection, request);
        var lagging = await LaggingAsync(collection, ct).ConfigureAwait(false);
        var vector = await embedder.EmbedQueryAsync(request.Query, ct).ConfigureAwait(false);

        // The index filters by the attributes it was given. A record whose new attributes are not there yet is judged
        // by the store and searched for by ID.
        var among = request.Among?.ToHashSet(StringComparer.Ordinal);
        var late = conditions.All.Count > 0 && lagging > 0 ? await LateMatchesAsync(collection, conditions, among, ct).ConfigureAwait(false) : [];
        var latecomers = late.Count > 0 ? await index.SearchAsync(ItemKind.Record, collection.Uid, request.Query, vector, null, late, late.Count, ct).ConfigureAwait(false) : null;

        for (var depth = FirstDepth(facts.Limits); ; depth *= 4)
        {
            var legs = await index.SearchAsync(ItemKind.Record, collection.Uid, request.Query, vector, conditions, among, depth, ct).ConfigureAwait(false);
            var exhausted = legs.Vector.Count < depth && legs.Keyword.Count < depth;
            if (latecomers is not null) legs = new Legs(Merge(legs.Vector, latecomers.Vector), Merge(legs.Keyword, latecomers.Keyword));
            var fused = Fusion.Fuse(legs, request.Query);

            // The index proposes, the store decides: deleted records drop out, conditions are judged on current values.
            var rows = new Dictionary<string, RecordRow>(StringComparer.Ordinal);
            foreach (var ids in fused.Select(c => c.Id).Chunk(500))
                foreach (var row in await store.ReadAsync(collection.Uid, ids, ct).ConfigureAwait(false)) rows[row.Id] = row;
            var hits = new List<SearchHit>();
            foreach (var candidate in fused)
            {
                if (!rows.TryGetValue(candidate.Id, out var row)) continue;
                var stored = Rules.FromJson(row.Attributes);
                if (Rules.Meets(stored, conditions)) hits.Add(new SearchHit(Present(collection, row, stored), candidate.Score));
            }

            if (hits.Count < request.Top && !exhausted && depth < MaxDepth) continue;
            var reason = EmptyReason.None;
            if (hits.Count == 0)
            {
                var (records, indexed) = await store.CountAsync(collection.Uid, ct).ConfigureAwait(false);
                reason = records == 0 ? EmptyReason.EmptyCollection
                    : indexed == 0 ? EmptyReason.NothingIndexed
                    : conditions.All.Count > 0 || among is not null ? EmptyReason.NothingMeetsConditions
                    : EmptyReason.NoCandidates;
            }

            var (ordered, rerank) = await Reranking.OrderAsync(reranker, request.Query, hits, h => h.Record.Searched, (h, score) => h with { RerankScore = score }, _ => false, ct).ConfigureAwait(false);
            return new SearchResult([.. ordered.Take(request.Top)],
                new SearchExplanation(legs.Vector.Count, legs.Keyword.Count, fused.Count, hits.Count, lagging, reason) { Rerank = rerank });
        }
    }

    public async Task<SyncStatus> SyncStatusAsync(CollectionRow? collection, CancellationToken ct)
    {
        if (collection is not null) _ = await LaggingAsync(collection, ct).ConfigureAwait(false);
        return await store.SyncStatusAsync(collection?.Uid, ct).ConfigureAwait(false);
    }

    /// <param name="ct">Ends it.</param>
    /// <param name="isLeft">Whether the documents of a collection are to be left to somebody who is loading them.</param>
    public async Task<ReconcileResult> ReconcileAsync(CancellationToken ct, Func<string, bool>? isLeft = null)
    {
        string? problem = null;
        try
        {
            foreach (var uid in await store.ListPurgesAsync(ct).ConfigureAwait(false)) await PurgeAsync(uid, ct).ConfigureAwait(false);
            problem = await _loader.CatchUpAsync(ct).ConfigureAwait(false);
            problem ??= await Documents.CatchUpAsync(ct, isLeft).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Rule == "index_unavailable")
        {
            problem ??= e.Message;
        }

        return new ReconcileResult(await store.SyncStatusAsync(null, ct).ConfigureAwait(false), problem);
    }

    public async ValueTask DisposeAsync()
    {
        await index.DisposeAsync().ConfigureAwait(false);
        await embedder.DisposeAsync().ConfigureAwait(false);
        if (reranker is not null) await reranker.DisposeAsync().ConfigureAwait(false);
        if (pages is not null) await pages.DisposeAsync().ConfigureAwait(false);
        await store.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Refuses a collection that was deleted since its handle was obtained.</summary>
    public Task RequireAsync(CollectionRow collection, CancellationToken ct) => LaggingAsync(collection, ct);

    private async Task PurgeAsync(string uid, CancellationToken ct)
    {
        await index.PurgeAsync(uid, ct).ConfigureAwait(false);
        await store.CompletePurgeAsync(uid, ct).ConfigureAwait(false);
    }

    private async Task<long> LaggingAsync(CollectionRow collection, CancellationToken ct) =>
        await store.CountLaggingAsync(collection.Uid, ct).ConfigureAwait(false) ?? throw Rules.MissingCollection(collection.Name);

    private async Task<IReadOnlyCollection<string>> LateMatchesAsync(CollectionRow collection, SearchConditions conditions, HashSet<string>? among, CancellationToken ct)
    {
        var keys = await store.Records.ListLaggingAsync(collection.Uid, null, MaxLaggingChecked, ct).ConfigureAwait(false);
        var rows = await store.ReadAsync(collection.Uid, [.. keys.Select(k => k.Id).Where(id => among is null || among.Contains(id))], ct).ConfigureAwait(false);
        return [.. rows.Where(r => Rules.Meets(Rules.FromJson(r.Attributes), conditions)).Select(r => r.Id)];
    }

    private static IReadOnlyList<Candidate> Merge(IReadOnlyList<Candidate> first, IReadOnlyList<Candidate> second) =>
        [.. first.Concat(second).GroupBy(c => c.Id, StringComparer.Ordinal).Select(g => g.MaxBy(c => c.Score)).OrderByDescending(c => c.Score).ThenBy(c => c.Id, StringComparer.Ordinal)];

    private static StoredRecord Present(CollectionRow collection, RecordRow row, Dictionary<string, string[]> attributes) => new(
        row.Id, row.Text, Rules.Typed(collection, attributes), row.Anchor is null ? null : Anchor.Parse(row.Anchor), row.Version, row.CreatedAt, row.UpdatedAt, row.Index) { SearchText = row.SearchText };

    private static string List(IReadOnlyList<AttributeDefinition> attributes) => attributes.Count == 0 ? "none" : string.Join(" · ", attributes);
}
