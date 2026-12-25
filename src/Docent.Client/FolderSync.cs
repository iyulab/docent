using System.Security.Cryptography;
using Docent.Core;

namespace Docent;

/// <summary>Where a server keeps the folders of a namespace.</summary>
/// <param name="Root">The folder that holds them, as a real path. Nothing outside of it is read.</param>
/// <param name="Name">The folder's name within it, which is all that callers get to know.</param>
internal sealed record FolderPlace(string Root, string Name);

/// <summary>One synchronization of a collection with its folder.</summary>
internal sealed class FolderSync(IFolderTarget target, CollectionRow collection, string folder, FolderSyncOptions options, FolderPlace? place = null)
{
    /// <summary>Documents go to the index together until they have this many passages, so that small ones share a call to the model.</summary>
    private const int FlushAt = 32;

    internal const string Unsupported = "docent does not read this kind of file";

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    private readonly string _known = place?.Name ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    private readonly Dictionary<string, (DocumentOutcome Outcome, string? From)> _outcomes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _problems = new(StringComparer.Ordinal);
    private readonly List<string> _behind = [];
    private long _behindPassages;
    private int _filesRead;
    private int _embedded;
    private int _picturesRead;

    /// <summary>Something that is ready to be stored: everything that could be refused has been checked.</summary>
    private delegate Task Step(CancellationToken ct);

    /// <summary>What a file is to the collection.</summary>
    private enum Finding
    {
        /// <summary>It is gone by now.</summary>
        Vanished,

        /// <summary>It is as the collection knows it.</summary>
        Same,

        /// <summary>It has the content of a document whose file is gone.</summary>
        Moved,

        /// <summary>It is not to be opened: no reader, or too large.</summary>
        Refused,

        /// <summary>The operating system does not let it be opened.</summary>
        Closed,

        /// <summary>Its content is to be read.</summary>
        New,
    }

    /// <summary>What a look at a file showed. The content is there when the file was opened.</summary>
    private sealed record Look(Finding Finding, FileFacts Seen, byte[]? Content = null, Unread? Refused = null, DocumentRow? Before = null);

    public async Task<FolderSyncResult> RunAsync(CancellationToken ct)
    {
        var (scan, known, gone) = await CompareAsync(ct).ConfigureAwait(false);
        var run = 0L;
        if (options.Attributes is null)
        {
            run = await BeginAsync(ct).ConfigureAwait(false);
            await foreach (var step in PrepareAsync(scan, known, gone, ct).ConfigureAwait(false)) await step(ct).ConfigureAwait(false);
        }
        else
        {
            // The attribute function may break a rule at the last file, and then nothing may have changed.
            var steps = new List<Step>();
            await foreach (var step in PrepareAsync(scan, known, gone, ct).ConfigureAwait(false)) steps.Add(step);
            run = await BeginAsync(ct).ConfigureAwait(false);
            foreach (var step in steps) await step(ct).ConfigureAwait(false);
        }

        await FlushAsync(ct).ConfigureAwait(false);
        foreach (var row in gone.Values) await RemoveAsync(row, ct).ConfigureAwait(false);
        await target.FinishRunAsync(run, ct).ConfigureAwait(false);
        return await ReportAsync(gone, ct).ConfigureAwait(false);
    }

    /// <summary>Refuses what a run would refuse about the folder.</summary>
    public Task CheckAsync(CancellationToken ct) => CompareAsync(ct);

    /// <summary>Says what a run would do, by the same rules, and changes nothing.</summary>
    public async Task<FolderPreview> PreviewAsync(CancellationToken ct)
    {
        var (scan, known, gone) = await CompareAsync(ct).ConfigureAwait(false);
        var changes = new List<PlannedChange>();
        foreach (var row in known.Values.Where(d => d.FromFolder && scan.IsInClosed(d.Name) && !scan.Closed.ContainsKey(d.Name)))
            changes.Add(new PlannedChange(row.State == DocumentRow.Withheld ? DocumentOutcome.Unchanged : DocumentOutcome.Changed, row.Name));

        foreach (var file in scan.Files.Values)
        {
            ct.ThrowIfCancellationRequested();
            var row = known.GetValueOrDefault(file.Name);
            var look = await LookAsync(file, row, gone, ct).ConfigureAwait(false);
            if (look.Finding == Finding.Vanished) continue;

            // What was withheld comes back as it was when its file still has the same content.
            var isSame = look.Finding == Finding.Same || (look.Refused is { } refused && row?.Reason == refused.Reason)
                || (look.Seen.Hash is { } hash && row?.File.Hash == hash && row.File.Reader == look.Seen.Reader && row.Pages?.WaitFor(target.ReaderFor(file.Name).Pictures) is not true);
            changes.Add(new PlannedChange(
                look.Finding == Finding.Moved ? DocumentOutcome.Renamed : row is null ? DocumentOutcome.Added : isSame ? DocumentOutcome.Unchanged : DocumentOutcome.Changed,
                file.Name, look.Before?.Name));
        }

        changes.AddRange(gone.Values.Where(d => !d.Name.EndsWith('/')).Select(d => new PlannedChange(DocumentOutcome.Removed, d.Name)));
        return new FolderPreview(place?.Name ?? folder, [.. changes.OrderBy(c => c.Name, StringComparer.Ordinal)], [.. scan.Closed.Keys]);
    }

    /// <summary>Puts the folder beside what the collection holds, and refuses what would remove everything by mistake.</summary>
    private async Task<(FolderScan Scan, Dictionary<string, DocumentRow> Known, Dictionary<string, DocumentRow> Gone)> CompareAsync(CancellationToken ct)
    {
        var scan = await Task.Run(() => FolderScan.Read(_root, place), ct).ConfigureAwait(false);
        var mirrored = await target.FolderAsync(ct).ConfigureAwait(false);
        if (mirrored is not null && mirrored != _known && !options.FolderMoved)
        {
            throw DocentException.Conflicting("other_folder",
                $"The collection '{collection.Name}' follows the folder '{mirrored}', not '{_known}'. Following another one would remove every document it does not hold.\nUse another collection, or say with {Option(nameof(FolderSyncOptions.FolderMoved))} that the folder has moved.", "folder");
        }

        var known = (await target.ListAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Name, StringComparer.Ordinal);
        var gone = known.Values.Where(d => d.FromFolder && !scan.Files.ContainsKey(d.Name) && !scan.Closed.ContainsKey(d.Name) && !scan.IsInClosed(d.Name)).ToDictionary(d => d.Id, StringComparer.Ordinal);
        if (gone.Count > 0 && scan.Files.Count == 0 && scan.Closed.Count == 0 && !options.FolderEmptied)
        {
            throw DocentException.Conflicting("folder_empty",
                $"The folder '{_known}' holds no files, and the collection '{collection.Name}' holds {gone.Count} from it, which would all be removed. A drive that is not connected looks like this. Nothing was changed.\nSay with {Option(nameof(FolderSyncOptions.FolderEmptied))} that the files are really gone.", "folder");
        }

        return (scan, known, gone);
    }

    /// <summary>An option as the caller writes it.</summary>
    private string Option(string name) => place is null ? $"{nameof(FolderSyncOptions)}.{name}" : $"'{System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name)}': true";

    private async Task<long> BeginAsync(CancellationToken ct)
    {
        var run = await target.BeginRunAsync(_known, ct).ConfigureAwait(false);
        return run == 0 ? throw Rules.MissingCollection(collection.Name) : run;
    }

    /// <summary>Compares the folder with what is known, file by file, and reads what differs.</summary>
    private async IAsyncEnumerable<Step> PrepareAsync(FolderScan scan, Dictionary<string, DocumentRow> known, Dictionary<string, DocumentRow> gone, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (name, why) in scan.Closed)
        {
            var unread = new Unread(DocumentReason.UnreadableFolder, $"the folder cannot be listed: {why}");
            yield return c => target.StoreUnreadAsync(name, new FileFacts(null, 0, 0, ""), unread, c);
        }

        // What lies in a folder that cannot be listed may have changed or be gone, so it is not quoted.
        foreach (var row in known.Values.Where(d => d.FromFolder && scan.IsInClosed(d.Name) && !scan.Closed.ContainsKey(d.Name)))
            yield return c => WithholdAsync(row, new Unread(DocumentReason.UnreadableFolder, "its folder cannot be listed"), c);

        foreach (var file in scan.Files.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (await PrepareAsync(file, known.GetValueOrDefault(file.Name), gone, ct).ConfigureAwait(false) is { } step) yield return step;
        }
    }

    private async Task<Step?> PrepareAsync(FoundFile file, DocumentRow? row, Dictionary<string, DocumentRow> gone, CancellationToken ct)
    {
        var look = await LookAsync(file, row, gone, ct).ConfigureAwait(false);
        switch (look.Finding)
        {
            case Finding.Vanished:
                return null;
            case Finding.Same:
                return await KeepAsync(row!, look.Content is null ? null : look.Seen, ct).ConfigureAwait(false);
            case Finding.Moved:
                var before = look.Before!;
                var attributes = await AttributesAsync(before, file.Name, ct).ConfigureAwait(false);
                return c => RenameAsync(before, file, look.Seen, attributes, look.Content!, attributes ?? before.Attributes, c);
            case Finding.Closed when row is { Passages: > 0 }:
                return c => WithholdAsync(row, look.Refused!, c);
            default:
                return look.Refused is { } unread
                    ? async c => await NoteAsync(await target.StoreUnreadAsync(file.Name, look.Seen, unread, c).ConfigureAwait(false), 0, null, c).ConfigureAwait(false)
                    : await StoreAsync(file, look.Seen, look.Content!, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Tells what a file is to the collection. It opens the file only when its size and time do not settle that, and reads no text out of it.</summary>
    private async Task<Look> LookAsync(FoundFile file, DocumentRow? row, Dictionary<string, DocumentRow> gone, CancellationToken ct)
    {
        var reader = target.ReaderFor(file.Name);
        var seen = new FileFacts(null, file.Size, Trusted(file), reader.Version);

        // What was withheld shows its content again only after a look at the file.
        var settled = row is not null && row.State != DocumentRow.Withheld && row.Reason is not (DocumentReason.UnreadableFolder or DocumentReason.UnreadableFile)
            && (row.File.Reader == reader.Version || (reader.IsMissing && row.State == DocumentRow.Readable)) // What another machine has read stays.
            && row.Pages?.WaitFor(reader.Pictures) is not true;
        if (settled && !options.CompareContents && seen.Modified != 0 && row!.File.Modified == seen.Modified && row.File.Size == seen.Size) return new Look(Finding.Same, seen);
        if (file.LeadsOut || (place is not null && !StaysInside(file.Path)))
            return new Look(Finding.Closed, seen with { Modified = 0 }, Refused: new Unread(DocumentReason.UnreadableFile, $"the file cannot be opened: {FolderScan.LeadsOut}"));
        if (file.Modified is not null && reader.ReadsNothing) return new Look(Finding.Refused, seen, Refused: new Unread(DocumentReason.Unsupported, Unsupported));
        if (file.Size > Array.MaxLength) return new Look(Finding.Refused, seen, Refused: new Unread(DocumentReason.TooLarge, "docent does not read files larger than 2 GB"));

        byte[] content;
        try
        {
            // Something without a size may be no file at all but a pipe, and opening that waits forever.
            content = file is { Size: 0, Modified: not null } ? [] : await File.ReadAllBytesAsync(file.Path, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            if (file.Modified is not null && e is FileNotFoundException or DirectoryNotFoundException)
            {
                // It went away between listing and reading.
                if (row is { FromFolder: true }) gone[row.Id] = row;
                return new Look(Finding.Vanished, seen);
            }

            return new Look(Finding.Closed, seen with { Modified = 0 }, Refused: new Unread(DocumentReason.UnreadableFile, $"the file cannot be opened: {FolderScan.Why(e)}"));
        }

        if (content.Length > 0) _filesRead++;
        seen = seen with { Hash = Convert.ToHexStringLower(SHA256.HashData(content)), Size = content.LongLength };
        if (settled && row!.File.Hash == seen.Hash) return new Look(Finding.Same, seen, content);
        if (row is null && gone.Values.FirstOrDefault(d => d.File.Hash == seen.Hash && d.File.Reader == seen.Reader && d.State != DocumentRow.Withheld) is { } before)
        {
            gone.Remove(before.Id);
            return new Look(Finding.Moved, seen, content, Before: before);
        }

        return new Look(Finding.New, seen, content);
    }

    /// <summary>Whether a file is still inside when it is about to be opened: a link may have changed since the folder was listed.</summary>
    private bool StaysInside(string path)
    {
        try
        {
            return FolderScan.IsWithin(FolderScan.RealPath(path), place!.Root);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task<Step> StoreAsync(FoundFile file, FileFacts seen, byte[] content, CancellationToken ct)
    {
        var reading = await target.ReadAsync(file.Name, file.Path, seen, content, options.Attributes is not null, ct).ConfigureAwait(false);
        var attributes = reading.Text is { } text && options.Attributes is { } of ? Rules.DocumentAttributes(collection, file.Name, of(file.Name, text) ?? new Dictionary<string, object>()) : null;
        return async c =>
        {
            var (written, passages, pictures) = await target.StoreAsync(reading, attributes, c).ConfigureAwait(false);
            _picturesRead += pictures;
            await NoteAsync(written, passages, null, c).ConfigureAwait(false);
        };
    }

    private async Task<Step> KeepAsync(DocumentRow row, FileFacts? file, CancellationToken ct)
    {
        var attributes = await AttributesAsync(row, row.Name, ct).ConfigureAwait(false);
        return async c =>
        {
            if (file is not null || !row.FromFolder) await target.ConfirmAsync(row.Id, file ?? row.File, c).ConfigureAwait(false);
            var changed = attributes is null ? null : await target.ChangeAttributesAsync(row.Id, attributes, c).ConfigureAwait(false);
            await NoteAsync(changed ?? new WrittenDocument(row.Id, row.Version, PutOutcome.Unchanged, row.IndexedVersion), row.Passages, null, c).ConfigureAwait(false);
        };
    }

    private async Task RenameAsync(DocumentRow row, FoundFile found, FileFacts file, string? attributes, byte[] content, string fallback, CancellationToken ct)
    {
        if (await target.RenameAsync(row.Id, row.Name, found.Name, file, ct).ConfigureAwait(false))
        {
            var changed = attributes is null ? null : await target.ChangeAttributesAsync(row.Id, attributes, ct).ConfigureAwait(false);
            await NoteAsync(changed ?? new WrittenDocument(row.Id, row.Version, PutOutcome.Unchanged, row.IndexedVersion), row.Passages, row.Name, ct).ConfigureAwait(false);
            return;
        }

        // Another synchronization was faster, or went another way. Storing the file under its name ends up at the same.
        var reading = await target.ReadAsync(found.Name, found.Path, file, content, needsText: false, ct).ConfigureAwait(false);
        var (written, passages, pictures) = await target.StoreAsync(reading, fallback, ct).ConfigureAwait(false);
        _picturesRead += pictures;
        await NoteAsync(written, passages, null, ct).ConfigureAwait(false);
        if ((await target.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Name == row.Name) is { } left) await RemoveAsync(left, ct).ConfigureAwait(false);
    }

    private async Task WithholdAsync(DocumentRow row, Unread why, CancellationToken ct)
    {
        await target.WithholdAsync(row.Id, why, ct).ConfigureAwait(false);
        _outcomes[row.Id] = (row.State == DocumentRow.Withheld ? DocumentOutcome.Unchanged : DocumentOutcome.Changed, null);
    }

    private async Task RemoveAsync(DocumentRow row, CancellationToken ct)
    {
        try
        {
            await target.DeleteAsync(row.Id, ct).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.Unavailable)
        {
            // It is not found any more; the rest of it goes next time.
            _problems[row.Id] = e.Message;
        }

        _outcomes[row.Id] = (DocumentOutcome.Removed, null);
    }

    /// <summary>The attributes the caller's function gives a stored document; null when there is nothing to ask.</summary>
    private async Task<string?> AttributesAsync(DocumentRow row, string name, CancellationToken ct)
    {
        if (options.Attributes is not { } of || row.State != DocumentRow.Readable) return null;
        return await target.ReadTextAsync(row.Id, ct).ConfigureAwait(false) is { } text
            ? Rules.DocumentAttributes(collection, name, of(name, text) ?? new Dictionary<string, object>())
            : null;
    }

    private async Task NoteAsync(WrittenDocument written, long passages, string? renamedFrom, CancellationToken ct)
    {
        _outcomes[written.Id] = (renamedFrom is null ? OutcomeOf(written.Outcome) : DocumentOutcome.Renamed, renamedFrom);
        if (written.IndexedVersion == written.Version) return;
        _behind.Add(written.Id);
        _behindPassages += passages;
        if (_behindPassages >= FlushAt) await FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        var (problems, embedded) = _behind.Count == 0 ? (new Dictionary<string, string>(), 0) : await target.LoadAsync(_behind, ct).ConfigureAwait(false);
        foreach (var (id, problem) in problems) _problems[id] = problem;
        _embedded += embedded;
        _behind.Clear();
        _behindPassages = 0;
    }

    private async Task<FolderSyncResult> ReportAsync(Dictionary<string, DocumentRow> gone, CancellationToken ct)
    {
        var rows = await target.ListAsync(ct).ConfigureAwait(false);
        var now = rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var changes = new List<DocumentChange>();
        foreach (var (id, (outcome, from)) in _outcomes)
        {
            if ((outcome == DocumentOutcome.Removed ? gone.GetValueOrDefault(id) : now.GetValueOrDefault(id)) is not { } row || row.Name.EndsWith('/')) continue;
            changes.Add(new DocumentChange(outcome, row.Present(collection), from, _problems.GetValueOrDefault(id)));
        }

        return new FolderSyncResult(place?.Name ?? folder, [.. changes.OrderBy(c => c.Document.Name, StringComparer.Ordinal)],
            [.. rows.Where(r => r.Reason is not null).OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => r.Present(collection))],
            await target.CountsAsync(ct).ConfigureAwait(false), _filesRead, _embedded) { PagesReadFromPictures = _picturesRead };
    }

    /// <summary>
    /// The time of modification, when an equal time later on will mean an unchanged file. A file modified within the
    /// clock's step of now can change again without its time changing.
    /// </summary>
    private static long Trusted(FoundFile file)
    {
        if (file.Modified is not { } modified) return 0;
        var step = modified.Ticks % TimeSpan.TicksPerSecond == 0 ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(20);
        return DateTime.UtcNow - modified < step ? 0 : modified.Ticks;
    }

    internal static DocumentOutcome OutcomeOf(PutOutcome outcome) => outcome switch
    {
        PutOutcome.Created => DocumentOutcome.Added,
        PutOutcome.Replaced => DocumentOutcome.Changed,
        _ => DocumentOutcome.Unchanged,
    };
}
