namespace Docent.Core;

/// <summary>A file as it was seen: what its content is, and the signs that tell cheaply whether it may have changed.</summary>
/// <param name="Hash">The SHA-256 of its content; null when it could not be read.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">When it was last modified, in ticks; 0 when that says nothing, so that the content is compared next time.</param>
/// <param name="Reader">What reads this kind of file, and which version of it.</param>
internal sealed record FileFacts(string? Hash, long Size, long Modified, string Reader);

/// <summary>A document as it goes into the store.</summary>
/// <param name="Name">Its name.</param>
/// <param name="FromFolder">Whether it mirrors a file of the collection's folder, and goes when the file goes.</param>
/// <param name="File">The file it came from.</param>
/// <param name="Extraction">What was read.</param>
/// <param name="Passages">How the text is cut.</param>
/// <param name="Attributes">Its attributes; null leaves those it has.</param>
internal sealed record DocumentDraft(string Name, bool FromFolder, FileFacts File, Extraction Extraction, IReadOnlyList<PassageSpan> Passages, string? Attributes);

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
}

/// <summary>A passage as it sits in the store.</summary>
internal sealed record PassageRow(string DocumentId, long Version, int Ordinal, int Start, int End, int? Page, IReadOnlyList<string> Headings, int? Tokens, string Text);

/// <summary>What a write did to a document.</summary>
internal sealed record WrittenDocument(string Id, long Version, PutOutcome Outcome, long IndexedVersion);

/// <summary>The source of truth for documents. Every method is one short unit of work.</summary>
internal interface IDocumentStore
{
    /// <summary>The documents as items to load; their passages are the parts.</summary>
    IIndexedItems Items { get; }

    /// <summary>Writes a document with its passages in one transaction; null when the collection is gone.</summary>
    Task<WrittenDocument?> WriteAsync(string uid, DocumentDraft draft, CancellationToken ct);

    /// <summary>Records what the file looks like now for a document whose content is the same.</summary>
    Task ConfirmAsync(string uid, string id, FileFacts file, CancellationToken ct);

    /// <summary>Gives a document other attributes, which makes it a new version.</summary>
    Task<WrittenDocument?> ChangeAttributesAsync(string uid, string id, string attributes, CancellationToken ct);

    /// <summary>Stops answering from a document whose file cannot be looked at, without forgetting its text.</summary>
    Task WithholdAsync(string uid, string id, string reason, string detail, CancellationToken ct);

    /// <summary>Gives a document another name; false when it no longer has the old one, or the new one is taken.</summary>
    Task<bool> RenameAsync(string uid, string id, string from, string to, FileFacts file, CancellationToken ct);

    Task<IReadOnlyList<DocumentRow>> ListAsync(string uid, CancellationToken ct);

    Task<DocumentRow?> FindAsync(string uid, string name, CancellationToken ct);

    /// <summary>The IDs of the documents with these names; names that are not there are passed over.</summary>
    Task<IReadOnlyCollection<string>> FindIdsAsync(string uid, IReadOnlyCollection<string> names, CancellationToken ct);

    Task<DocumentRow?> GetAsync(string uid, string id, CancellationToken ct);

    Task<(DocumentRow Row, string Text)?> ReadTextAsync(string uid, string id, CancellationToken ct);

    /// <summary>A document's passages from one ordinal to another, in order.</summary>
    Task<IReadOnlyList<PassageRow>> ReadPassagesAsync(string id, long version, int from, int to, CancellationToken ct);

    /// <summary>Those of the given parts that belong to the current version of a document that is readable and wholly indexed.</summary>
    Task<IReadOnlyList<(string Part, PassageRow Passage, DocumentRow Document)>> ReadVisibleAsync(string uid, IReadOnlyCollection<string> parts, CancellationToken ct);

    /// <summary>The documents that could not be read, or only in part, by name.</summary>
    Task<IReadOnlyList<DocumentRow>> ListNotCoveredAsync(string uid, int limit, CancellationToken ct);

    /// <summary>The counts of one collection, or of all that have documents.</summary>
    Task<IReadOnlyDictionary<string, DocumentCounts>> CountAsync(string? uid, CancellationToken ct);

    /// <summary>The folder the collection mirrors; null when there is none.</summary>
    Task<string?> FolderAsync(string uid, CancellationToken ct);

    /// <summary>Notes that a synchronization with a folder starts, and gives its number.</summary>
    Task<long> BeginRunAsync(string uid, string folder, CancellationToken ct);

    Task FinishRunAsync(string uid, long run, CancellationToken ct);
}
