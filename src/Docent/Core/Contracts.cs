namespace Docent.Core;

/// <summary>The limits an instance was created with.</summary>
internal sealed record InstanceLimits(int MaxTextLength, int MaxBatchSize, int MaxResults, int MaxQueryLength);

/// <summary>What an instance knows about itself.</summary>
internal sealed record InstanceFacts(int Format, string State, EmbeddingSpace Space, InstanceLimits Limits)
{
    public const int CurrentFormat = 1;
    public const string Creating = "creating";
    public const string Ready = "ready";
}

/// <summary>A collection. <paramref name="Uid"/> is new each time the name is created, so it also names the generation.</summary>
internal sealed record CollectionRow(string Uid, string Namespace, string Name, string? Description, IReadOnlyList<AttributeDefinition> Attributes, DateTimeOffset CreatedAt, long Records = 0, long Lagging = 0);

/// <summary>A record as it goes into the store.</summary>
internal sealed record RecordDraft(string Id, string Text, string Attributes, string? Anchor, string Hash);

/// <summary>A record as it sits in the store.</summary>
internal sealed record RecordRow(string Id, string Text, string Attributes, string? Anchor, long Version, long IndexedVersion, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public IndexState Index => IndexedVersion == Version ? IndexState.Current : IndexedVersion == 0 ? IndexState.NotIndexed : IndexState.Lagging;
}

/// <summary>What a write did to one record.</summary>
internal sealed record WrittenRecord(string Id, long Version, PutOutcome Outcome, long IndexedVersion);

/// <summary>Names a record across collections.</summary>
internal readonly record struct RecordKey(string CollectionUid, string Id);

/// <summary>A record leased for loading into the index.</summary>
internal sealed record LeasedRecord(RecordKey Key, string Text, string Attributes, long Version);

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

    /// <summary>Marks the record as absent from the index; false when there is no such record.</summary>
    Task<bool> MarkNotIndexedAsync(RecordKey key, CancellationToken ct);

    /// <summary>
    /// Leases a record in order to delete it, and marks it as absent from the index so that an interrupted deletion
    /// shows. False when somebody else holds the lease, null when there is no such record.
    /// </summary>
    Task<bool?> LeaseForDeletionAsync(RecordKey key, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Deletes the record if the lease is still held.</summary>
    Task<bool> DeleteLeasedAsync(RecordKey key, string owner, CancellationToken ct);

    /// <summary>Leases those of the given records that lag and that nobody else is loading, and reads their latest version.</summary>
    Task<IReadOnlyList<LeasedRecord>> LeaseAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Extends the leases that are still held and names their records; the others were lost.</summary>
    Task<IReadOnlyList<string>> RenewAsync(string uid, IReadOnlyCollection<string> ids, string owner, TimeSpan duration, CancellationToken ct);

    /// <summary>Ends a lease after loading a version, recording it if it is still the latest.</summary>
    Task<LoadEnd> CompleteLoadAsync(RecordKey key, string owner, long version, CancellationToken ct);

    Task ReleaseAsync(string uid, string owner, CancellationToken ct);

    /// <summary>Lagging records, in key order, after the given key.</summary>
    Task<IReadOnlyList<RecordKey>> ListLaggingAsync(string? uid, RecordKey? after, int limit, CancellationToken ct);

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

    /// <summary>The record is gone: what was loaded is an orphan.</summary>
    Gone,
}

/// <summary>An entry for the index.</summary>
internal sealed record IndexEntry(RecordKey Key, string Text, float[] Vector, IReadOnlyDictionary<string, string[]> Attributes);

/// <summary>A candidate from one leg, with that leg's own score.</summary>
internal readonly record struct Candidate(string Id, double Score);

/// <summary>What the two legs returned, best first. Their scores are not comparable with each other.</summary>
internal sealed record Legs(IReadOnlyList<Candidate> Vector, IReadOnlyList<Candidate> Keyword);

/// <summary>The way to find records. It is never asked what a record says.</summary>
internal interface ISearchIndex : IAsyncDisposable
{
    /// <summary>Creates the index relations, clearing what an interrupted creation left. Called once, when the instance is created.</summary>
    Task ProvisionAsync(CancellationToken ct);

    /// <summary>Opens the index relations that are already there.</summary>
    Task OpenAsync(CancellationToken ct);

    Task ReplaceAsync(IReadOnlyList<IndexEntry> entries, CancellationToken ct);

    Task DeleteAsync(RecordKey key, CancellationToken ct);

    Task PurgeAsync(string collectionUid, CancellationToken ct);

    /// <summary>Searches both legs within a collection; <paramref name="onlyIds"/> narrows the search to those records.</summary>
    Task<Legs> SearchAsync(string collectionUid, string query, float[] vector, SortedDictionary<string, string[]>? conditions, IReadOnlyCollection<string>? onlyIds, int depth, CancellationToken ct);
}

/// <summary>Turns text into vectors.</summary>
internal interface IEmbedder : IAsyncDisposable
{
    EmbeddingSpace Space { get; }

    Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct);

    Task<float[]> EmbedQueryAsync(string query, CancellationToken ct);
}
