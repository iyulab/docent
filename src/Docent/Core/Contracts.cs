namespace Docent.Core;

/// <summary>The limits an instance was created with.</summary>
internal sealed record InstanceLimits(int MaxTextLength, int MaxBatchSize, int MaxResults, int MaxQueryLength, int MaxPassageLength = DocentLimits.DefaultMaxPassageLength);

/// <summary>What an instance knows about itself.</summary>
internal sealed record InstanceFacts(int Format, string State, EmbeddingSpace Space, InstanceLimits Limits)
{
    public const int CurrentFormat = 2;
    public const string Creating = "creating";
    public const string Ready = "ready";
}

/// <summary>A collection. <paramref name="Uid"/> is new each time the name is created, so it also names the generation.</summary>
internal sealed record CollectionRow(string Uid, string Namespace, string Name, string? Description, IReadOnlyList<AttributeDefinition> Attributes, DateTimeOffset CreatedAt, long Records = 0, long Lagging = 0);

/// <summary>One condition of a search, on normalized values: one of them is wanted (<paramref name="AnyOf"/>), or all of them.</summary>
internal sealed record SearchCondition(string Name, IReadOnlyList<string> Values, bool AnyOf);

/// <summary>The conditions of a search; all must hold.</summary>
internal sealed record SearchConditions(IReadOnlyList<SearchCondition> All)
{
    public static readonly SearchConditions None = new([]);

    /// <summary>The conditions without alternatives: every set of single values that meets them. There is always at least one.</summary>
    public IReadOnlyList<IReadOnlyList<(string Name, string Value)>> Combinations()
    {
        List<List<(string, string)>> sets = [[.. All.Where(c => !c.AnyOf).SelectMany(c => c.Values.Select(v => (c.Name, v)))]];
        foreach (var condition in All.Where(c => c.AnyOf))
            sets = [.. sets.SelectMany(set => condition.Values.Select(v => new List<(string, string)>([.. set, (condition.Name, v)])))];
        return sets;
    }
}

/// <summary>A record as it goes into the store.</summary>
internal sealed record RecordDraft(string Id, string Text, string Attributes, string? Anchor, string Hash);

/// <summary>A record as it sits in the store.</summary>
internal sealed record RecordRow(string Id, string Text, string Attributes, string? Anchor, long Version, long IndexedVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public IndexState Index => IndexedVersion == Version ? IndexState.Current : IndexedVersion == 0 ? IndexState.NotIndexed : IndexState.Lagging;
}

/// <summary>What a write did to one record.</summary>
internal sealed record WrittenRecord(string Id, long Version, PutOutcome Outcome, long IndexedVersion);

/// <summary>What the index can hold. Each kind is searched on its own.</summary>
internal enum ItemKind
{
    Record,
    Document,
}

/// <summary>Names an item across collections.</summary>
internal readonly record struct ItemKey(ItemKind Kind, string CollectionUid, string Id);

/// <summary>A piece of an item's text with an ID of its own. Each piece has its own vector and is found by itself.</summary>
internal sealed record ItemPart(string Id, string Text);

/// <summary>An item leased for loading into the index, at its latest version.</summary>
internal sealed record LeasedItem(ItemKey Key, long Version, string Attributes, IReadOnlyList<ItemPart> Parts);

/// <summary>
/// The store's side of loading: which items of one kind are behind in the index, and who is loading them. An item is
/// loaded by one holder of its lease at a time.
/// </summary>
internal interface IIndexedItems
{
    ItemKind Kind { get; }

    /// <summary>Marks the item as absent from the index; false when there is no such item.</summary>
    Task<bool> MarkNotIndexedAsync(ItemKey key, CancellationToken ct);

    /// <summary>
    /// Leases an item in order to delete it, and marks it as absent from the index so that an interrupted deletion
    /// shows. False when somebody else holds the lease, null when there is no such item.
    /// </summary>
    Task<bool?> LeaseForDeletionAsync(ItemKey key, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Deletes the item if the lease is still held.</summary>
    Task<bool> DeleteLeasedAsync(ItemKey key, string owner, CancellationToken ct);

    /// <summary>Leases those of the given items that lag and that nobody else is loading, and reads their latest version.</summary>
    Task<IReadOnlyList<LeasedItem>> LeaseAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Extends the leases that are still held and names their items; the others were lost.</summary>
    Task<IReadOnlyList<string>> RenewAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Ends a lease after loading a version, recording it if it is still the latest.</summary>
    Task<LoadEnd> CompleteLoadAsync(ItemKey key, string owner, long version, CancellationToken ct);

    Task ReleaseAsync(string uid, string owner, CancellationToken ct);

    /// <summary>Those of the given items that exist and lag.</summary>
    Task<IReadOnlyList<string>> StillLaggingAsync(string uid, IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>Lagging items, in key order, after the given key.</summary>
    Task<IReadOnlyList<ItemKey>> ListLaggingAsync(string? uid, ItemKey? after, int limit, CancellationToken ct);
}

/// <summary>The source of truth. Every method is one short unit of work; none waits for the index or a model.</summary>
internal interface IRecordStore : IAsyncDisposable
{
    /// <summary>Where the store is, without secrets.</summary>
    string Location { get; }

    /// <summary>The kind of store, for people.</summary>
    string Kind { get; }

    /// <summary>Reads the instance's facts; null when there is no instance here.</summary>
    Task<InstanceFacts?> ReadFactsAsync(CancellationToken ct);

    /// <summary>Holds the instance's creation lock, across processes.</summary>
    Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct);

    /// <summary>Creates the tables if absent and records the facts.</summary>
    Task WriteFactsAsync(InstanceFacts facts, CancellationToken ct);

    Task<(CollectionRow Row, bool Created)> EnsureCollectionAsync(CollectionRow wanted, CancellationToken ct);

    Task<CollectionRow?> FindCollectionAsync(string ns, string name, CancellationToken ct);

    Task<IReadOnlyList<CollectionRow>> ListCollectionsAsync(string? ns, CancellationToken ct);

    /// <summary>Removes the collection and its records, and remembers that its index entries are to be purged.</summary>
    Task<bool> DeleteCollectionAsync(string uid, CancellationToken ct);

    Task<IReadOnlyList<string>> ListPurgesAsync(CancellationToken ct);

    Task CompletePurgeAsync(string uid, CancellationToken ct);

    /// <summary>Writes a batch in one transaction; null when the collection is gone.</summary>
    Task<IReadOnlyList<WrittenRecord>?> WriteAsync(string uid, IReadOnlyList<RecordDraft> drafts, CancellationToken ct);

    Task<IReadOnlyList<RecordRow>> ReadAsync(string uid, IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>The records as items to load.</summary>
    IIndexedItems Records { get; }

    /// <summary>The documents, which live beside the records.</summary>
    IDocumentStore Documents { get; }

    Task<SyncStatus> SyncStatusAsync(string? uid, CancellationToken ct);

    /// <summary>How many records of the collection lag; null when the collection is gone.</summary>
    Task<long?> CountLaggingAsync(string uid, CancellationToken ct);

    /// <summary>How many records the collection has, and how many of them have reached the index at some version.</summary>
    Task<(long Records, long Indexed)> CountAsync(string uid, CancellationToken ct);
}

/// <summary>How a load ended.</summary>
internal enum LoadEnd
{
    /// <summary>The loaded version is the latest and is recorded.</summary>
    Recorded,

    /// <summary>A newer version arrived, or the lease was lost: load again.</summary>
    Superseded,

    /// <summary>The item is gone: what was loaded is an orphan.</summary>
    Gone,
}

/// <summary>An item for the index: its parts, each with its vector. An item without parts leaves nothing there.</summary>
internal sealed record IndexEntry(ItemKey Key, IReadOnlyList<(ItemPart Part, float[] Vector)> Parts, IReadOnlyDictionary<string, string[]> Attributes);

/// <summary>A candidate part from one leg, with that leg's own score.</summary>
internal readonly record struct Candidate(string Id, double Score);

/// <summary>What the two legs returned, best first. Their scores are not comparable with each other.</summary>
internal sealed record Legs(IReadOnlyList<Candidate> Vector, IReadOnlyList<Candidate> Keyword);

/// <summary>The way to find items. It is never asked what an item says.</summary>
internal interface ISearchIndex : IAsyncDisposable
{
    /// <summary>Creates the index relations, clearing what an interrupted creation left. Called once, when the instance is created.</summary>
    Task ProvisionAsync(CancellationToken ct);

    /// <summary>Opens the index relations that are already there.</summary>
    Task OpenAsync(CancellationToken ct);

    /// <summary>Puts items in place of what the index held of them. The two legs change one after the other.</summary>
    Task ReplaceAsync(IReadOnlyList<IndexEntry> entries, CancellationToken ct);

    Task DeleteAsync(ItemKey key, CancellationToken ct);

    /// <summary>Removes everything of a collection, whatever its kind.</summary>
    Task PurgeAsync(string collectionUid, CancellationToken ct);

    /// <summary>Searches both legs for one kind of item within a collection; <paramref name="onlyIds"/> narrows the search to those items.</summary>
    Task<Legs> SearchAsync(ItemKind kind, string collectionUid, string query, float[] vector, SearchConditions? conditions, IReadOnlyCollection<string>? onlyIds, int depth, CancellationToken ct);
}

/// <summary>Turns text into vectors.</summary>
internal interface IEmbedder : IAsyncDisposable
{
    EmbeddingSpace Space { get; }

    /// <summary>Counts the model's tokens; null when the model does not say how many it takes.</summary>
    TokenMeter? Tokens => null;

    Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct);

    Task<float[]> EmbedQueryAsync(string query, CancellationToken ct);
}
