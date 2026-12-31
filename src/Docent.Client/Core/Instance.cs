namespace Docent.Core;

/// <summary>
/// An open instance, wherever it runs. The public classes only check that arguments are there and pass everything on to
/// this, so what a program sees does not depend on which implementation the connection string chose.
/// </summary>
internal interface IDocentInstance : IAsyncDisposable
{
    EmbeddingSpace Space { get; }

    InstanceLimits Limits { get; }

    /// <summary>The longest passage in the model's tokens; null when the model does not say.</summary>
    int? MaxPassageTokens { get; }

    /// <summary>The namespace callers get when they name none.</summary>
    string OwnNamespace { get; }

    /// <summary>Refuses a namespace this connection cannot work in.</summary>
    void CheckNamespace(string key);

    Task<InstanceDescription> DescribeAsync(CancellationToken ct);

    /// <summary>The status of one collection, or of everything this connection can see.</summary>
    Task<SyncStatus> SyncStatusAsync(CollectionRow? collection, CancellationToken ct);

    Task<ReconcileResult> ReconcileAsync(CancellationToken ct);

    Task<(CollectionRow Row, bool Created)> EnsureAsync(string ns, string name, string? description, IReadOnlyList<AttributeDefinition> attributes, CancellationToken ct);

    Task<CollectionRow> GetCollectionAsync(string ns, string name, CancellationToken ct);

    Task<IReadOnlyList<CollectionInfo>> ListCollectionsAsync(string ns, CancellationToken ct);

    Task DeleteCollectionAsync(string ns, string name, string? confirm, CancellationToken ct);

    Task<IReadOnlyList<PutResult>> PutAsync(CollectionRow collection, IReadOnlyList<DocentRecord> records, CancellationToken ct);

    Task<StoredRecord?> GetAsync(CollectionRow collection, string id, CancellationToken ct);

    Task<bool> DeleteAsync(CollectionRow collection, string id, CancellationToken ct);

    Task<SearchResult> SearchAsync(CollectionRow collection, SearchRequest request, CancellationToken ct);

    Task<DocumentChange> PutDocumentAsync(CollectionRow collection, string name, byte[] content, IDictionary<string, object>? attributes, CancellationToken ct);

    Task<StoredDocument?> GetDocumentAsync(CollectionRow collection, string name, CancellationToken ct);

    Task<bool> DeleteDocumentAsync(CollectionRow collection, string name, CancellationToken ct);

    Task<IReadOnlyList<DocumentInfo>> ListDocumentsAsync(CollectionRow collection, CancellationToken ct);

    Task<DocumentCounts> CountDocumentsAsync(CollectionRow collection, CancellationToken ct);

    Task<DocumentSearchResult> SearchDocumentsAsync(CollectionRow collection, SearchRequest request, CancellationToken ct);

    Task<PassageWindow> ReadPassageAsync(CollectionRow collection, PassageLocation location, int before, int after, CancellationToken ct);

    Task<DocumentTables> ListTablesAsync(CollectionRow collection, string name, CancellationToken ct);

    Task<TableAnswer> QueryTablesAsync(CollectionRow collection, string name, string sql, CancellationToken ct);

    /// <summary>The collection's documents as the other side of a folder.</summary>
    Task<IFolderTarget> FolderTargetAsync(CollectionRow collection, CancellationToken ct);
}

/// <summary>What reads a kind of file where the instance runs.</summary>
/// <param name="Version">Its name and version. A document is read again when this changes.</param>
/// <param name="IsMissing">Whether that machine lacks what it takes, so that another one may do better.</param>
/// <param name="ReadsNothing">Whether this kind of file is not read at all, so that it need not be opened.</param>
/// <param name="Pictures">What reads the pages that are pictures; null when nothing does.</param>
internal sealed record ReaderFacts(string Version, bool IsMissing = false, bool ReadsNothing = false, PictureReaderFacts? Pictures = null);

/// <summary>What reads pages from their pictures.</summary>
/// <param name="Version">The model and its version. Pages are read again when this changes.</param>
/// <param name="Limit">The most pages it is given of one document.</param>
internal sealed record PictureReaderFacts(string Version, int Limit);

/// <summary>Why a file gives no text.</summary>
internal sealed record Unread(string Reason, string Detail);

/// <summary>A file that was opened and is about to be stored.</summary>
/// <param name="Name">The document's name.</param>
/// <param name="File">The file as it was seen.</param>
/// <param name="Text">Its text, when it was asked for and there is any.</param>
/// <param name="Content">What the target needs to store it.</param>
internal sealed record Reading(string Name, FileFacts File, string? Text, object Content);

/// <summary>What storing did, how many passages the document has now, and how many of its pages a model was asked to read.</summary>
internal sealed record StoredFile(WrittenDocument Written, long Passages, int PicturesRead = 0);

/// <summary>What a synchronization needs from the collection it brings in step with a folder. Every call is one unit of work.</summary>
internal interface IFolderTarget
{
    ReaderFacts ReaderFor(string name);

    /// <summary>The folder the collection mirrors; null when there is none.</summary>
    Task<string?> FolderAsync(CancellationToken ct);

    Task<IReadOnlyList<DocumentRow>> ListAsync(CancellationToken ct);

    Task<DocumentCounts> CountsAsync(CancellationToken ct);

    /// <summary>Notes that a synchronization with a folder starts, and gives its number.</summary>
    Task<long> BeginRunAsync(string folder, CancellationToken ct);

    Task FinishRunAsync(long run, CancellationToken ct);

    /// <summary>Gets a file ready to be stored, without storing anything; its text only when that is needed.</summary>
    Task<Reading> ReadAsync(string name, string path, FileFacts file, byte[] content, bool needsText, CancellationToken ct);

    /// <summary>Stores a file that was read; null attributes leave those the document has.</summary>
    Task<StoredFile> StoreAsync(Reading reading, string? attributes, CancellationToken ct);

    /// <summary>Stores the name of something that cannot be read, and why.</summary>
    Task<WrittenDocument> StoreUnreadAsync(string name, FileFacts file, Unread why, CancellationToken ct);

    /// <summary>Records what the file looks like now for a document whose content is the same.</summary>
    Task ConfirmAsync(string id, FileFacts file, CancellationToken ct);

    /// <summary>Gives a document other attributes; null when it has them already or is gone.</summary>
    Task<WrittenDocument?> ChangeAttributesAsync(string id, string attributes, CancellationToken ct);

    /// <summary>Stops answering from a document whose file cannot be looked at, without forgetting its text.</summary>
    Task WithholdAsync(string id, Unread why, CancellationToken ct);

    /// <summary>Gives a document another name; false when it no longer has the old one, or the new one is taken.</summary>
    Task<bool> RenameAsync(string id, string from, string to, FileFacts file, CancellationToken ct);

    /// <summary>The text that is kept of a document; null when it is gone.</summary>
    Task<string?> ReadTextAsync(string id, CancellationToken ct);

    Task<bool> DeleteAsync(string id, CancellationToken ct);

    /// <summary>Makes stored documents searchable. Gives what stays behind with the reason, and how many passages the model was given.</summary>
    Task<(IReadOnlyDictionary<string, string> Problems, int Embedded)> LoadAsync(IReadOnlyCollection<string> ids, CancellationToken ct);
}
