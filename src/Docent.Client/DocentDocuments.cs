using Docent.Core;

namespace Docent;

/// <summary>
/// The documents of a collection. Everything that was read once is searched and read again without the files. An instance
/// inside the process reads files with the package <c>Docent.Files</c>; a server brings its own readers.
/// </summary>
public sealed class DocentDocuments
{
    private readonly IDocentInstance _instance;
    private readonly CollectionRow _row;

    internal DocentDocuments(IDocentInstance instance, CollectionRow row) => (_instance, _row) = (instance, row);

    /// <summary>The longest passage documents are cut into, in characters.</summary>
    public int MaxPassageLength => _instance.Limits.MaxPassageLength;

    /// <summary>The longest passage in tokens, which is all the instance's model takes; null when the model does not say.</summary>
    public int? MaxPassageTokens => _instance.MaxPassageTokens;

    /// <summary>Finds passages by meaning and by words.</summary>
    /// <param name="query">What to look for.</param>
    /// <param name="top">How many passages to return at most.</param>
    /// <param name="where">Conditions on the documents' attributes; all must hold. Several values for a multi attribute mean «has all of them».</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The passages, and what the search could not cover: documents that could not be read are always named.</returns>
    public Task<DocumentSearchResult> SearchAsync(string query, int top = 10, IDictionary<string, object>? where = null, CancellationToken cancellationToken = default) =>
        SearchAsync(where is null ? new SearchRequest(query) { Top = top } : new SearchRequest(query) { Top = top, Where = where }, cancellationToken);

    /// <summary>Finds passages by meaning and by words.</summary>
    public Task<DocumentSearchResult> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _instance.SearchDocumentsAsync(_row, request, cancellationToken);
    }

    /// <summary>Reads a passage again, with the passages around it. The file is not needed.</summary>
    /// <param name="location">The passage's location, as a search gave it.</param>
    /// <param name="before">How many passages before it to read too.</param>
    /// <param name="after">How many passages after it to read too.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DocentException"><c>location_outdated</c> when the document has changed since, <c>document_not_found</c> when it is gone.</exception>
    public Task<PassageWindow> ReadAsync(PassageLocation location, int before = 0, int after = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        return _instance.ReadPassageAsync(_row, location, before, after, cancellationToken);
    }

    /// <summary>Lists the documents by name, with those that could not be read and why.</summary>
    public Task<IReadOnlyList<DocumentInfo>> ListAsync(CancellationToken cancellationToken = default) => _instance.ListDocumentsAsync(_row, cancellationToken);

    /// <summary>Gets a document with its whole text and its passages; null when there is none of this name.</summary>
    public Task<StoredDocument?> GetAsync(string name, CancellationToken cancellationToken = default) => _instance.GetDocumentAsync(_row, name, cancellationToken);

    /// <summary>Names the tables of an Excel workbook and their columns, to be asked with <see cref="QueryTablesAsync"/>.</summary>
    /// <param name="name">The document's name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DocentException">
    /// <c>document_not_found</c>; <c>document_not_readable</c>; or <c>no_tables</c> when the document is no workbook, has no
    /// rows, or was read by a version that kept no tables.
    /// </exception>
    public Task<DocumentTables> ListTablesAsync(string name, CancellationToken cancellationToken = default) => _instance.ListTablesAsync(_row, name, cancellationToken);

    /// <summary>
    /// Asks the tables of an Excel workbook, to count, add up, compare or rank rows: passages are only some of them. The query
    /// can only read the tables of this document, and is stopped after ten seconds.
    /// </summary>
    /// <param name="name">The document's name.</param>
    /// <param name="sql">One <c>SELECT</c> as SQLite takes it, with the names <see cref="ListTablesAsync"/> gives.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The rows, and which columns and rows of the sheet they were made from.</returns>
    /// <exception cref="DocentException">
    /// What <see cref="ListTablesAsync"/> refuses; <c>invalid_sql</c> with what the database says, as for a column that is not
    /// there; <c>only_select</c>; <c>too_slow</c>; or <c>too_large</c>.
    /// </exception>
    public Task<TableAnswer> QueryTablesAsync(string name, string sql, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return _instance.QueryTablesAsync(_row, name, sql, cancellationToken);
    }

    /// <summary>
    /// Deletes a document from the instance; false when there was none of this name. The file it came from is not
    /// touched, so synchronizing its folder brings it back as long as it is there.
    /// </summary>
    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => _instance.DeleteDocumentAsync(_row, name, cancellationToken);

    /// <summary>Counts the documents and says how far they follow their folder.</summary>
    public Task<DocumentCounts> CountAsync(CancellationToken cancellationToken = default) => _instance.CountDocumentsAsync(_row, cancellationToken);

    /// <summary>
    /// Reads one file and makes it searchable. The same name replaces the document. A file that cannot be read is not an
    /// error: it is kept by name with the reason, and searches say that it was not covered.
    /// </summary>
    /// <param name="name">The document's name. Its end says what kind of file it is.</param>
    /// <param name="content">The file's content.</param>
    /// <param name="attributes">What is known about the document, in the collection's declared attributes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What happened, and why the document is not searchable when it is not.</returns>
    /// <exception cref="DocentException">The name or an attribute breaks a rule.</exception>
    public Task<DocumentChange> PutAsync(string name, byte[] content, IDictionary<string, object>? attributes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return _instance.PutDocumentAsync(_row, name, content, attributes, cancellationToken);
    }

    /// <summary>
    /// Brings the collection in step with a folder and its sub-folders: new files are added, changed ones read again,
    /// renamed ones follow, and those that are gone are removed. Files that did not change are not opened. The folder is
    /// only read. Hidden files and the lock files of office programs are passed over.
    /// </summary>
    /// <remarks>
    /// Each document changes at once, and a synchronization that was interrupted is finished by the next one. Several
    /// processes may synchronize the same folder at the same time. Documents put one by one, and records, are not touched.
    /// </remarks>
    /// <param name="folder">The folder. A collection follows one folder.</param>
    /// <param name="options">How to do it.</param>
    /// <param name="cancellationToken">Cancels the call. What was done until then stays.</param>
    /// <returns>What happened to each document, and what could not be read.</returns>
    /// <exception cref="DocentException">
    /// <c>folder_not_found</c> or <c>folder_not_readable</c>; <c>other_folder</c> when the collection follows another one;
    /// <c>folder_empty</c> when the folder holds no files any more and every document from it would be removed;
    /// or the rule an attribute breaks. The collection is then as it was.
    /// </exception>
    public async Task<FolderSyncResult> SyncFolderAsync(string folder, FolderSyncOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return await new FolderSync(await _instance.FolderTargetAsync(_row, cancellationToken).ConfigureAwait(false), _row, folder, options ?? new FolderSyncOptions()).RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Says what <see cref="SyncFolderAsync"/> would do with the folder as it is now, and changes nothing. For a look
    /// before documents are removed, above all when nobody watches: a part of the folder that is not connected looks as
    /// if its files were gone.
    /// </summary>
    /// <remarks>
    /// Files whose size or time differs are opened to compare their content, but no text is read out of them. So a
    /// document counts as changed when its file is to be read again, also when the text turns out to be the same, and
    /// what <see cref="FolderSyncOptions.Attributes"/> would change is not told.
    /// </remarks>
    /// <param name="folder">The folder.</param>
    /// <param name="options">The options the synchronization would get.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What would happen to each document.</returns>
    /// <exception cref="DocentException">What <see cref="SyncFolderAsync"/> refuses about the folder is refused here too.</exception>
    public async Task<FolderPreview> PreviewFolderAsync(string folder, FolderSyncOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return await new FolderSync(await _instance.FolderTargetAsync(_row, cancellationToken).ConfigureAwait(false), _row, folder, options ?? new FolderSyncOptions()).PreviewAsync(cancellationToken).ConfigureAwait(false);
    }
}
