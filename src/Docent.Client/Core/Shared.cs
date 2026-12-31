namespace Docent.Core;

/// <summary>The limits an instance was created with.</summary>
internal sealed record InstanceLimits(int MaxTextLength, int MaxBatchSize, int MaxResults, int MaxQueryLength, int MaxPassageLength = DocentLimits.DefaultMaxPassageLength);

/// <summary>A collection. <paramref name="Uid"/> is new each time the name is created, so it also names the generation.</summary>
internal sealed record CollectionRow(string Uid, string Namespace, string Name, string? Description, IReadOnlyList<AttributeDefinition> Attributes, DateTimeOffset CreatedAt);

/// <summary>How many records a collection holds, and how many of them have a version the index does not have yet.</summary>
internal readonly record struct RecordCounts(long Records, long Lagging);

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

/// <summary>A file as it was seen: what its content is, and the signs that tell cheaply whether it may have changed.</summary>
/// <param name="Hash">The SHA-256 of its content; null when it could not be read.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">When it was last modified, in ticks; 0 when that says nothing, so that the content is compared next time.</param>
/// <param name="Reader">What reads this kind of file, and which version of it.</param>
internal sealed record FileFacts(string? Hash, long Size, long Modified, string Reader);

/// <summary>A document as it sits in the store, without its text.</summary>
internal sealed record DocumentRow(
    string Id, string Name, bool FromFolder, FileFacts File, string State, string? Reason, string? Detail, string Attributes,
    long Passages, long Version, long IndexedVersion, DateTimeOffset UpdatedAt)
{
    /// <summary>It has text.</summary>
    public const string Readable = "readable";

    /// <summary>Its file was read and gave no text.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>Its file cannot be looked at now. The text is kept, unseen, until the file is read again.</summary>
    public const string Withheld = "withheld";

    public IndexState Index => State == Readable && IndexedVersion == Version ? IndexState.Current : IndexState.NotIndexed;

    public bool IsLagging => IndexedVersion != Version;

    /// <summary>The document as callers see it.</summary>
    public DocumentInfo Present(CollectionRow collection) => new(
        Name, Rules.Typed(collection, Rules.FromJson(Attributes)), State == Readable ? Passages : 0, Reason, Detail, Index, Version, File.Size, File.Hash, File.Reader, UpdatedAt);
}

/// <summary>What a write did to a document.</summary>
internal sealed record WrittenDocument(string Id, long Version, PutOutcome Outcome, long IndexedVersion);
