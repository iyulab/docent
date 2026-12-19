namespace Docent.Core;

/// <summary>The operations of an open instance. It knows the store, the index and the model only by their contracts.</summary>
internal sealed class RecordCore(IRecordStore store, ISearchIndex index, IEmbedder embedder, InstanceFacts facts, LoaderTiming? timing = null) : IAsyncDisposable
{
    private const int FusionConstant = 60;
    private const int MaxDepth = 3200;
    private const int MaxLaggingChecked = 1000;
    private readonly IndexLoader _loader = new(store.Records, index, embedder, timing ?? LoaderTiming.Default);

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
        Rules.CollectionName(name);
        if (confirm != name)
            throw DocentException.Invalid("confirmation_required", $"Deleting the collection '{name}' removes all its records. Pass its name again as 'confirm' to go ahead.", name);
        var row = await store.FindCollectionAsync(ns, name, ct).ConfigureAwait(false) ?? throw Missing(name);
        if (!await store.DeleteCollectionAsync(row.Uid, ct).ConfigureAwait(false)) throw Missing(name);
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
        if (records.Count > facts.Limits.MaxBatchSize)
            throw DocentException.Invalid("batch_too_large", $"The batch holds {records.Count} records; this instance accepts {facts.Limits.MaxBatchSize} at a time.", "records");
        var drafts = new RecordDraft[records.Count];
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            int? position = records.Count == 1 ? null : i;
            var record = records[i] ?? throw DocentException.Invalid("invalid_record", $"Record #{i + 1} of the batch (index {i}) is null.", "records", i);
            Rules.RecordId(record.Id, position);
            if (!positions.TryAdd(record.Id, i))
                throw DocentException.Invalid("duplicate_id", $"Records #{positions[record.Id] + 1} and #{i + 1} of the batch have the same ID '{record.Id}', so it is unclear which one is meant.", "id", i);
            Rules.Text(record.Text, facts.Limits.MaxTextLength, position);
            var attributes = Rules.ToJson(Rules.Attributes(collection, record.Attributes, position));
            var anchor = record.Anchor?.Json;
            drafts[i] = new RecordDraft(record.Id, record.Text, attributes, anchor, Rules.Hash(record.Text, attributes, anchor));
        }

        if (drafts.Length == 0) return [];
        var written = await store.WriteAsync(collection.Uid, drafts, ct).ConfigureAwait(false) ?? throw Missing(collection.Name);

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
        if (string.IsNullOrWhiteSpace(request.Query)) throw DocentException.Invalid("empty_query", "The query is empty.", "query");
        if (request.Query.Length > facts.Limits.MaxQueryLength)
            throw DocentException.Invalid("query_too_long", $"The query is {request.Query.Length} characters long; this instance accepts {facts.Limits.MaxQueryLength}.", "query");
        if (request.Top < 1 || request.Top > facts.Limits.MaxResults)
            throw DocentException.Invalid("invalid_top", $"'Top' is {request.Top}; it must be 1 to {facts.Limits.MaxResults}.", "top");
        var conditions = Rules.Attributes(collection, request.Where, null);
        var lagging = await LaggingAsync(collection, ct).ConfigureAwait(false);
        var vector = await embedder.EmbedQueryAsync(request.Query, ct).ConfigureAwait(false);

        // The index filters by the attributes it was given. A record whose new attributes are not there yet is judged
        // by the store and searched for by ID.
        var late = conditions.Count > 0 && lagging > 0 ? await LateMatchesAsync(collection, conditions, ct).ConfigureAwait(false) : [];
        var latecomers = late.Count > 0 ? await index.SearchAsync(ItemKind.Record, collection.Uid, request.Query, vector, null, late, late.Count, ct).ConfigureAwait(false) : null;

        for (var depth = Math.Max(request.Top * 4, 50); ; depth *= 4)
        {
            var legs = await index.SearchAsync(ItemKind.Record, collection.Uid, request.Query, vector, conditions, null, depth, ct).ConfigureAwait(false);
            var exhausted = legs.Vector.Count < depth && legs.Keyword.Count < depth;
            if (latecomers is not null) legs = new Legs(Merge(legs.Vector, latecomers.Vector), Merge(legs.Keyword, latecomers.Keyword));
            var fused = Fuse(legs);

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
                    : conditions.Count > 0 ? EmptyReason.NoRecordMeetsConditions
                    : EmptyReason.NoCandidates;
            }

            return new SearchResult([.. hits.Take(request.Top)],
                new SearchExplanation(legs.Vector.Count, legs.Keyword.Count, fused.Count, hits.Count, lagging, reason));
        }
    }

    public async Task<SyncStatus> SyncStatusAsync(CollectionRow? collection, CancellationToken ct)
    {
        if (collection is not null) _ = await LaggingAsync(collection, ct).ConfigureAwait(false);
        return await store.SyncStatusAsync(collection?.Uid, ct).ConfigureAwait(false);
    }

    public async Task<ReconcileResult> ReconcileAsync(CancellationToken ct)
    {
        string? problem = null;
        try
        {
            foreach (var uid in await store.ListPurgesAsync(ct).ConfigureAwait(false)) await PurgeAsync(uid, ct).ConfigureAwait(false);
            ItemKey? after = null;
            while (true)
            {
                var page = await store.Records.ListLaggingAsync(null, after, 500, ct).ConfigureAwait(false);
                if (page.Count == 0) break;
                foreach (var group in page.GroupBy(k => k.CollectionUid))
                    problem ??= (await _loader.LoadAsync(group.Key, group.Select(k => k.Id), ct).ConfigureAwait(false)).Values.FirstOrDefault();
                after = page[^1];
            }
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
        await store.DisposeAsync().ConfigureAwait(false);
    }

    public static DocentException Missing(string name) => DocentException.Missing("collection_not_found", $"The collection '{name}' does not exist here, or was deleted since this handle was obtained.", name);

    private async Task PurgeAsync(string uid, CancellationToken ct)
    {
        await index.PurgeAsync(uid, ct).ConfigureAwait(false);
        await store.CompletePurgeAsync(uid, ct).ConfigureAwait(false);
    }

    private async Task<long> LaggingAsync(CollectionRow collection, CancellationToken ct) =>
        await store.CountLaggingAsync(collection.Uid, ct).ConfigureAwait(false) ?? throw Missing(collection.Name);

    private async Task<IReadOnlyCollection<string>> LateMatchesAsync(CollectionRow collection, SortedDictionary<string, string[]> conditions, CancellationToken ct)
    {
        var keys = await store.Records.ListLaggingAsync(collection.Uid, null, MaxLaggingChecked, ct).ConfigureAwait(false);
        var rows = await store.ReadAsync(collection.Uid, [.. keys.Select(k => k.Id)], ct).ConfigureAwait(false);
        return [.. rows.Where(r => Rules.Meets(Rules.FromJson(r.Attributes), conditions)).Select(r => r.Id)];
    }

    private static IReadOnlyList<Candidate> Merge(IReadOnlyList<Candidate> first, IReadOnlyList<Candidate> second) =>
        [.. first.Concat(second).GroupBy(c => c.Id, StringComparer.Ordinal).Select(g => g.MaxBy(c => c.Score)).OrderByDescending(c => c.Score)];

    /// <summary>
    /// Reciprocal rank fusion: the legs' scores have different scales, their orders do not. When two legs disagree
    /// symmetrically the fused scores tie, and the record that holds the query's own words goes first.
    /// </summary>
    internal static List<Candidate> Fuse(Legs legs)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < legs.Keyword.Count; i++) words.TryAdd(legs.Keyword[i].Id, i);
        foreach (var leg in new[] { legs.Vector, legs.Keyword })
            for (var i = 0; i < leg.Count; i++)
                scores[leg[i].Id] = scores.GetValueOrDefault(leg[i].Id) + 1.0 / (FusionConstant + i + 1);
        return [.. scores.Select(s => new Candidate(s.Key, s.Value))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => words.GetValueOrDefault(c.Id, int.MaxValue))
            .ThenBy(c => c.Id, StringComparer.Ordinal)];
    }

    private static StoredRecord Present(CollectionRow collection, RecordRow row, Dictionary<string, string[]> attributes) => new(
        row.Id, row.Text, Rules.Typed(collection, attributes), row.Anchor is null ? null : Anchor.Parse(row.Anchor), row.Version, row.CreatedAt, row.UpdatedAt, row.Index);

    private static string List(IReadOnlyList<AttributeDefinition> attributes) => attributes.Count == 0 ? "none" : string.Join(" · ", attributes);
}
