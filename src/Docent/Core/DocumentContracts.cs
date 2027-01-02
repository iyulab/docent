namespace Docent.Core;

/// <summary>A document as it goes into the store.</summary>
/// <param name="Name">Its name.</param>
/// <param name="FromFolder">Whether it mirrors a file of the collection's folder, and goes when the file goes.</param>
/// <param name="File">The file it came from.</param>
/// <param name="Extraction">What was read.</param>
/// <param name="Passages">How the text is cut.</param>
/// <param name="Attributes">Its attributes; null leaves those it has.</param>
internal sealed record DocumentDraft(string Name, bool FromFolder, FileFacts File, Extraction Extraction, IReadOnlyList<PassageSpan> Passages, string? Attributes);

/// <summary>Where a passage comes from, when it is more than a stretch of text on a page.</summary>
/// <param name="ReadBy">The model that read it from a picture.</param>
/// <param name="Sheet">The sheet of a workbook it is on.</param>
/// <param name="Cells">Its cells there.</param>
/// <param name="ColumnHeaders">What stands above its columns.</param>
/// <param name="HeaderCells">Where that stands.</param>
/// <param name="IsComment">Whether it is a comment on the cell.</param>
/// <param name="IsSlide">Whether its page is a slide.</param>
/// <param name="IsNotes">Whether it is what the speaker noted for the slide.</param>
/// <param name="CoveredCells">The places in the rows of a table that merged cells cover.</param>
/// <param name="MaybeContinuedCells">The empty places at the top of a table that may go on from the page before.</param>
internal sealed record PassageOrigin(
    string? ReadBy = null, string? Sheet = null, string? Cells = null, string? ColumnHeaders = null, string? HeaderCells = null, bool IsComment = false, bool IsSlide = false, bool IsNotes = false,
    IReadOnlyList<CoveredCell>? CoveredCells = null, IReadOnlyList<ContinuedCell>? MaybeContinuedCells = null);

/// <summary>A passage as it sits in the store.</summary>
internal sealed record PassageRow(string DocumentId, long Version, int Ordinal, int Start, int End, int? Page, IReadOnlyList<string> Headings, int? Tokens, string Text, PassageOrigin? Origin = null, string? SearchText = null);

/// <summary>A found passage and the collection it is in.</summary>
/// <param name="Collection">The collection.</param>
/// <param name="Hit">The passage.</param>
/// <param name="SearchText">What it is searched with besides its words.</param>
/// <param name="Named">Whether it is a row of a workbook that the query names by the code in one of its cells.</param>
internal sealed record FoundPassage(CollectionRow Collection, PassageHit Hit, string? SearchText = null, bool Named = false);

/// <summary>What a search over some collections found. The counts are in the order of the collections.</summary>
internal sealed record FoundPassages(
    IReadOnlyList<FoundPassage> Hits,
    int VectorCandidates,
    int KeywordCandidates,
    int Candidates,
    int Accepted,
    IReadOnlyList<DocumentCounts> Counts,
    IReadOnlyList<(CollectionRow Collection, DocumentInfo Document)> NotCovered,
    EmptyReason EmptyReason,
    RerankReport? Rerank);

/// <summary>The source of truth for documents. Every method is one short unit of work.</summary>
internal interface IDocumentStore
{
    /// <summary>The documents as items to load; their passages are the parts.</summary>
    IIndexedItems Items { get; }

    /// <summary>What was read from the pictures of pages.</summary>
    IPageStore Pages { get; }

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

    /// <summary>The tables of a workbook as data; null for other documents and for those that are not there.</summary>
    Task<IReadOnlyList<DataTable>?> ReadTablesAsync(string uid, string id, CancellationToken ct);

    /// <summary>The readable documents whose text holds all of the given strings, by name. ASCII capitals in the text count as small letters; the strings have none.</summary>
    Task<IReadOnlyList<DocumentRow>> ListHoldingAsync(string uid, IReadOnlyCollection<string> strings, CancellationToken ct);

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
