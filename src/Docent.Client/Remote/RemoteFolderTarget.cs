using Docent.Core;

namespace Docent.Remote;

/// <summary>A collection on a server, as the other side of a folder on this one. Only the files whose content is new go over the wire.</summary>
internal sealed class RemoteFolderTarget(Http http, CollectionRow collection, string path) : IFolderTarget
{
    private const string AnyOther = "*";
    private IReadOnlyDictionary<string, ReaderFacts> _readers = new Dictionary<string, ReaderFacts>();
    private string? _folder;

    /// <summary>Asks what the collection follows and what the server can read.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        var answer = await CallAsync("look", new FolderCall(), ct).ConfigureAwait(false);
        (_folder, _readers) = (answer.Folder, answer.Readers!);
    }

    public ReaderFacts ReaderFor(string name) => _readers.GetValueOrDefault(Path.GetExtension(name).ToLowerInvariant()) ?? _readers[AnyOther];

    public Task<string?> FolderAsync(CancellationToken ct) => Task.FromResult(_folder);

    public async Task<IReadOnlyList<DocumentRow>> ListAsync(CancellationToken ct) => (await CallAsync("list", new FolderCall(), ct).ConfigureAwait(false)).Documents!;

    public async Task<DocumentCounts> CountsAsync(CancellationToken ct) =>
        (await http.SendAsync<CollectionBody>(HttpMethod.Get, path[..^"/folder/".Length], null, collection.Uid, ct).ConfigureAwait(false)).Documents;

    public async Task<long> BeginRunAsync(string folder, CancellationToken ct) => (await CallAsync("begin", new FolderCall(Folder: folder), ct).ConfigureAwait(false)).Run;

    public Task FinishRunAsync(long run, CancellationToken ct) => CallAsync("finish", new FolderCall(Run: run), ct);

    public async Task<Reading> ReadAsync(string name, string file, FileFacts facts, byte[] content, bool needsText, CancellationToken ct)
    {
        if (!needsText) return new Reading(name, facts, null, content);

        // Every file of the folder is asked about before the first one is stored, so the content is not kept until then.
        using var body = Http.File(content, null);
        var answer = await http.SendOrNullAsync<FolderAnswer>(HttpMethod.Put, $"{path}readings/{Uri.EscapeDataString(name)}", body, collection.Uid, ct).ConfigureAwait(false);
        return new Reading(name, facts, answer!.Text, file);
    }

    public async Task<StoredFile> StoreAsync(Reading reading, string? attributes, CancellationToken ct)
    {
        var modified = reading.File.Modified;
        if (reading.Content is not byte[] content)
        {
            content = await ReadAgainAsync((string)reading.Content, reading.Name, ct).ConfigureAwait(false);

            // What changed since it was looked at is compared again next time, also with what its attributes come from.
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)) != reading.File.Hash) modified = 0;
        }

        using var body = Http.File(content, attributes is null ? null : Wire.Values(collection, Rules.FromJson(attributes)));
        var answer = await http.SendOrNullAsync<FolderAnswer>(HttpMethod.Put, $"{path}files/{Uri.EscapeDataString(reading.Name)}?modified={modified}", body, collection.Uid, ct).ConfigureAwait(false);
        return new StoredFile(answer!.Written!, answer.Passages, answer.PicturesRead);
    }

    public async Task<WrittenDocument> StoreUnreadAsync(string name, FileFacts file, Unread why, CancellationToken ct) =>
        (await CallAsync("unread", new FolderCall(Name: name, File: file, Why: why), ct).ConfigureAwait(false)).Written!;

    public Task ConfirmAsync(string id, FileFacts file, CancellationToken ct) => CallAsync("confirm", new FolderCall(id, File: file), ct);

    public async Task<WrittenDocument?> ChangeAttributesAsync(string id, string attributes, CancellationToken ct) =>
        (await CallAsync("attributes", new FolderCall(id, Attributes: Wire.Values(collection, Rules.FromJson(attributes))), ct).ConfigureAwait(false)).Written;

    public Task WithholdAsync(string id, Unread why, CancellationToken ct) => CallAsync("withhold", new FolderCall(id, Why: why), ct);

    public async Task<bool> RenameAsync(string id, string from, string to, FileFacts file, CancellationToken ct) =>
        (await CallAsync("rename", new FolderCall(id, Name: from, To: to, File: file), ct).ConfigureAwait(false)).Done;

    public async Task<string?> ReadTextAsync(string id, CancellationToken ct) => (await CallAsync("text", new FolderCall(id), ct).ConfigureAwait(false)).Text;

    public async Task<bool> DeleteAsync(string id, CancellationToken ct) => (await CallAsync("delete", new FolderCall(id), ct).ConfigureAwait(false)).Done;

    public async Task<(IReadOnlyDictionary<string, string> Problems, int Embedded)> LoadAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var answer = await CallAsync("load", new FolderCall(Ids: ids), ct).ConfigureAwait(false);
        return (answer.Problems!, answer.Embedded);
    }

    private static async Task<byte[]> ReadAgainAsync(string file, string name, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw DocentException.NotAvailable("file_changed", $"The file '{name}' could be read a moment ago and cannot be now ({FolderScan.Why(e)}). Synchronize again.", e, name);
        }
    }

    private Task<FolderAnswer> CallAsync(string call, FolderCall body, CancellationToken ct) => http.SendAsync<FolderAnswer>(HttpMethod.Post, path + call, body, collection.Uid, ct);
}
