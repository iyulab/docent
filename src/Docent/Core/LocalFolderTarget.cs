namespace Docent.Core;

/// <summary>A collection of an instance inside this process, as the other side of a folder.</summary>
internal sealed class LocalFolderTarget(DocumentCore core, DocumentReading files, CollectionRow collection) : IFolderTarget
{
    public ReaderFacts ReaderFor(string name) => files.ReaderFor(name);

    public Task<string?> FolderAsync(CancellationToken ct) => core.Store.FolderAsync(collection.Uid, ct);

    public Task<IReadOnlyList<DocumentRow>> ListAsync(CancellationToken ct) => core.Store.ListAsync(collection.Uid, ct);

    public Task<DocumentCounts> CountsAsync(CancellationToken ct) => core.CountsAsync(collection, ct);

    public Task<long> BeginRunAsync(string folder, CancellationToken ct) => core.Store.BeginRunAsync(collection.Uid, folder, ct);

    public Task FinishRunAsync(long run, CancellationToken ct) => core.Store.FinishRunAsync(collection.Uid, run, ct);

    public async Task<Reading> ReadAsync(string name, string path, FileFacts file, byte[] content, bool needsText, CancellationToken ct)
    {
        var read = await files.ReadAsync(collection.Uid, name, file.Hash!, content, ct).ConfigureAwait(false);
        return new Reading(name, file, needsText && read.Extraction.Blocks.Count > 0 ? read.Extraction.Text : null, read);
    }

    public async Task<StoredFile> StoreAsync(Reading reading, string? attributes, CancellationToken ct)
    {
        var (extraction, picturesRead) = ((Extraction, int))reading.Content;
        var draft = core.Draft(reading.Name, true, reading.File, extraction, attributes);
        return new StoredFile(await core.WriteAsync(collection, draft, ct).ConfigureAwait(false), draft.Passages.Count, picturesRead);
    }

    public Task<WrittenDocument> StoreUnreadAsync(string name, FileFacts file, Unread why, CancellationToken ct) =>
        core.WriteAsync(collection, new DocumentDraft(name, true, file, Extraction.Unreadable(why.Reason, why.Detail), [], null), ct);

    public Task ConfirmAsync(string id, FileFacts file, CancellationToken ct) => core.Store.ConfirmAsync(collection.Uid, id, file, ct);

    public Task<WrittenDocument?> ChangeAttributesAsync(string id, string attributes, CancellationToken ct) => core.Store.ChangeAttributesAsync(collection.Uid, id, attributes, ct);

    public Task WithholdAsync(string id, Unread why, CancellationToken ct) => core.Store.WithholdAsync(collection.Uid, id, why.Reason, why.Detail, ct);

    public Task<bool> RenameAsync(string id, string from, string to, FileFacts file, CancellationToken ct) => core.Store.RenameAsync(collection.Uid, id, from, to, file, ct);

    public async Task<string?> ReadTextAsync(string id, CancellationToken ct) => (await core.Store.ReadTextAsync(collection.Uid, id, ct).ConfigureAwait(false))?.Text;

    public Task<bool> DeleteAsync(string id, CancellationToken ct) => core.DeleteAsync(collection, id, ct);

    public async Task<(IReadOnlyDictionary<string, string> Problems, int Embedded)> LoadAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var embedded = 0;
        return (await core.LoadAsync(collection, ids, ct, count => embedded += count).ConfigureAwait(false), embedded);
    }
}
