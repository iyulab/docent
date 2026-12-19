using Docent.Core;

namespace Docent;

/// <summary>
/// The documents of a collection. Reading files needs the package <c>Docent.Files</c>, which adds <c>PutAsync</c> and
/// <c>SyncFolderAsync</c> here; everything that was read once is searched and read again without the files.
/// </summary>
public sealed class DocentDocuments
{
    internal DocentDocuments(DocumentCore core, CollectionRow collection) => (Core, Collection) = (core, collection);

    internal DocumentCore Core { get; }

    internal CollectionRow Collection { get; }

    /// <summary>The longest passage documents are cut into, in characters.</summary>
    public int MaxPassageLength => Core.Limits.MaxPassageLength;

    /// <summary>The longest passage in tokens, which is all the instance's model takes; null when the model does not say.</summary>
    public int? MaxPassageTokens => Core.Tokens?.Limit;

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
        return Core.SearchAsync(Collection, request, cancellationToken);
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
        return Core.ReadAsync(Collection, location, before, after, cancellationToken);
    }

    /// <summary>Lists the documents by name, with those that could not be read and why.</summary>
    public Task<IReadOnlyList<DocumentInfo>> ListAsync(CancellationToken cancellationToken = default) => Core.ListAsync(Collection, cancellationToken);

    /// <summary>Gets a document with its whole text and its passages; null when there is none of this name.</summary>
    public Task<StoredDocument?> GetAsync(string name, CancellationToken cancellationToken = default) => Core.GetAsync(Collection, name, cancellationToken);

    /// <summary>
    /// Deletes a document from the instance; false when there was none of this name. The file it came from is not
    /// touched, so synchronizing its folder brings it back as long as it is there.
    /// </summary>
    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => Core.DeleteByNameAsync(Collection, name, cancellationToken);

    /// <summary>Counts the documents and says how far they follow their folder.</summary>
    public Task<DocumentCounts> CountAsync(CancellationToken cancellationToken = default) => Core.CountsAsync(Collection, cancellationToken);
}
