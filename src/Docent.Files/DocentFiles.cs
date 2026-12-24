using System.Security.Cryptography;
using Docent.Core;
using Docent.Readers;

namespace Docent;

/// <summary>Reads files into a collection's documents.</summary>
public static class DocentFiles
{
    /// <summary>The kinds of file that are read, by the end of their name.</summary>
    public static IReadOnlyList<string> Extensions { get; } = [".pdf", ".docx", ".doc", ".hwpx", ".hwp", ".md", ".markdown", ".txt"];

    /// <summary>
    /// Reads one file and makes it searchable. The same name replaces the document. A file that cannot be read is not an
    /// error: it is kept by name with the reason, and searches say that it was not covered.
    /// </summary>
    /// <param name="documents">The collection's documents.</param>
    /// <param name="name">The document's name. Its end says what kind of file it is.</param>
    /// <param name="content">The file's content.</param>
    /// <param name="attributes">What is known about the document, in the collection's declared attributes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What happened, and why the document is not searchable when it is not.</returns>
    /// <exception cref="DocentException">The name or an attribute breaks a rule.</exception>
    public static async Task<DocumentChange> PutAsync(this DocentDocuments documents, string name, byte[] content, IDictionary<string, object>? attributes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(content);
        Rules.DocumentName(name);
        var (core, collection) = (documents.Core, documents.Collection);
        var reader = FileReaders.For(name);

        // Rules first: what is refused is not read.
        _ = DocumentCore.AttributesOf(collection, name, attributes ?? new Dictionary<string, object>());
        var extraction = await Task.Run(() => reader.Read(content), cancellationToken).ConfigureAwait(false);
        var file = new FileFacts(Convert.ToHexStringLower(SHA256.HashData(content)), content.LongLength, 0, reader.Version);
        var written = await core.WriteAsync(collection, core.Draft(collection, name, false, file, extraction, attributes ?? new Dictionary<string, object>()), cancellationToken).ConfigureAwait(false);
        var problems = written.IndexedVersion == written.Version ? null : await core.LoadAsync(collection, [written.Id], cancellationToken).ConfigureAwait(false);
        var row = await core.Store.GetAsync(collection.Uid, written.Id, cancellationToken).ConfigureAwait(false)
            ?? throw DocentException.NotAvailable("document_changed", $"The document '{name}' was deleted while it was being stored. Store it again.", subject: name);
        return new DocumentChange(Outcome(written.Outcome), DocumentCore.Present(collection, row), null, problems?.GetValueOrDefault(written.Id));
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
    /// <param name="documents">The collection's documents.</param>
    /// <param name="folder">The folder. A collection follows one folder.</param>
    /// <param name="options">How to do it.</param>
    /// <param name="cancellationToken">Cancels the call. What was done until then stays.</param>
    /// <returns>What happened to each document, and what could not be read.</returns>
    /// <exception cref="DocentException">
    /// <c>folder_not_found</c> or <c>folder_not_readable</c>; <c>other_folder</c> when the collection follows another one;
    /// <c>folder_empty</c> when the folder holds no files any more and every document from it would be removed;
    /// or the rule an attribute breaks. The collection is then as it was.
    /// </exception>
    public static Task<FolderSyncResult> SyncFolderAsync(this DocentDocuments documents, string folder, FolderSyncOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return new FolderSync(documents.Core, documents.Collection, folder, options ?? new FolderSyncOptions()).RunAsync(cancellationToken);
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
    /// <param name="documents">The collection's documents.</param>
    /// <param name="folder">The folder.</param>
    /// <param name="options">The options the synchronization would get.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What would happen to each document.</returns>
    /// <exception cref="DocentException">What <see cref="SyncFolderAsync"/> refuses about the folder is refused here too.</exception>
    public static Task<FolderPreview> PreviewFolderAsync(this DocentDocuments documents, string folder, FolderSyncOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return new FolderSync(documents.Core, documents.Collection, folder, options ?? new FolderSyncOptions()).PreviewAsync(cancellationToken);
    }

    internal static DocumentOutcome Outcome(PutOutcome outcome) => outcome switch
    {
        PutOutcome.Created => DocumentOutcome.Added,
        PutOutcome.Replaced => DocumentOutcome.Changed,
        _ => DocumentOutcome.Unchanged,
    };
}
