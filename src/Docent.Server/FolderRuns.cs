using System.Collections.Concurrent;
using System.Text.Json;
using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>What a program asks for when a collection is to follow a folder of the server.</summary>
internal sealed record FolderSyncBody(string? Folder, bool Preview = false, bool CompareContents = false, bool FolderMoved = false, bool FolderEmptied = false);

/// <summary>How the last synchronization of a collection went, as far as this server ran it.</summary>
internal sealed record FolderRunBody(
    string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, int? Added = null, int? Changed = null, int? Renamed = null, int? Removed = null, int? Unchanged = null,
    int? FilesRead = null, int? PassagesEmbedded = null, string? Problem = null, ErrorBody? Error = null);

/// <summary>A collection and the folder it follows.</summary>
internal sealed record FolderBody(FolderState? Follows, DocumentCounts Documents, FolderRunBody? Run);

/// <summary>What a synchronization would do.</summary>
internal sealed record FolderPreviewBody(string Folder, int Added, int Changed, int Renamed, int Removed, int Unchanged, IReadOnlyList<PlannedChange> Changes, IReadOnlyList<string> ClosedFolders);

/// <summary>
/// Brings collections in step with folders the server can see. Each namespace has a folder of its own under the root of
/// the settings, named like it, and nothing outside of that is read for it, also not through links.
/// </summary>
internal sealed class FolderRuns(LocalInstance instance, Gate gate, FoldersInStep inStep, string? root, ServerLog log) : IAsyncDisposable
{
    private const string Base = "/v1/collections/{collection}/folder";
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, (Task Task, FolderRunBody Body)> _runs = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(Base + "/sync", async (HttpContext context, string collection) =>
        {
            var row = await NamespaceApi.CollectionAsync(instance, gate, context, collection, KeyAccess.Write);
            var body = await context.JsonAsync<FolderSyncBody>();
            var ct = context.RequestAborted;
            var (path, place) = Find(row.Namespace, body.Folder ?? throw DocentException.Invalid("missing_field", "The body has no 'folder'.", "folder"));
            var sync = new FolderSync(await instance.FolderTargetAsync(row, ct), row, path,
                new FolderSyncOptions { CompareContents = body.CompareContents, FolderMoved = body.FolderMoved, FolderEmptied = body.FolderEmptied }, place);
            if (body.Preview)
            {
                var preview = await sync.PreviewAsync(ct);
                await context.AnswerAsync(new FolderPreviewBody(preview.Folder, preview.Added, preview.Changed, preview.Renamed, preview.Removed, preview.Unchanged, preview.Changes, preview.ClosedFolders));
                return;
            }

            // What the run would refuse is refused here, to whoever asks for it.
            await sync.CheckAsync(ct);
            Start(row, place.Name, sync);
            await AnswerAsync(context, row, ct);
        });
        app.MapGet(Base, async (HttpContext context, string collection) =>
            await AnswerAsync(context, await NamespaceApi.CollectionAsync(instance, gate, context, collection, KeyAccess.Read), context.RequestAborted));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_runs.Values.Select(r => r.Task)).ConfigureAwait(false);
        _stop.Dispose();
    }

    private void Start(CollectionRow row, string name, FolderSync sync)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(row.Uid, out var last) && !last.Task.IsCompleted)
                throw DocentException.Conflicting("sync_running", $"The collection '{row.Name}' is being brought in step with its folder already. Ask how far it is with GET …/folder, and start again when it is done.", "folder");
            var started = new FolderRunBody("running", DateTimeOffset.UtcNow);
            var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runs[row.Uid] = (RunAsync(), started);
            begin.SetResult();

            async Task RunAsync()
            {
                await begin.Task.ConfigureAwait(false);
                Turns.WorkFor(row.Namespace);
                FolderRunBody ended;
                try
                {
                    inStep.Begin(row.Uid);
                    var result = await sync.RunAsync(_stop.Token).ConfigureAwait(false);
                    ended = started with
                    {
                        State = "finished", Added = result.Added, Changed = result.Changed, Renamed = result.Renamed, Removed = result.Removed, Unchanged = result.Unchanged,
                        FilesRead = result.FilesRead, PassagesEmbedded = result.PassagesEmbedded, Problem = result.Problem,
                    };
                }
                catch (OperationCanceledException)
                {
                    ended = started with { State = "interrupted" };
                }
                catch (Exception e)
                {
                    log.FolderFailed(row.Namespace, row.Name, name, e);
                    ended = started with { State = "failed", Error = ErrorBody.From(e as DocentException ?? DocentException.NotAvailable("server_failed", $"The server failed on this synchronization ({e.GetType().Name}).")) };
                }

                inStep.End(row.Uid);
                ended = ended with { EndedAt = DateTimeOffset.UtcNow };
                log.FolderDone(row.Namespace, row.Name, name, ended);
                lock (_lock) _runs[row.Uid] = (Task.CompletedTask, ended);
            }
        }
    }

    /// <summary>Says how far it is: at once or, with «wait», when it is done or that many seconds have passed.</summary>
    private async Task AnswerAsync(HttpContext context, CollectionRow row, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(Math.Clamp(context.Whole("wait") ?? 0, 0, LongestWait.TotalSeconds));
        if (_runs.TryGetValue(row.Uid, out var run) && !run.Task.IsCompleted) await Task.WhenAny(run.Task, Task.Delay(wait, ct)).ConfigureAwait(false);
        var counts = await instance.CountDocumentsAsync(row, ct).ConfigureAwait(false);
        var last = _runs.TryGetValue(row.Uid, out run) ? run.Body : null;
        await context.AnswerAsync(new FolderBody(counts.Folder, counts with { Folder = null }, last), last is { EndedAt: null } ? StatusCodes.Status202Accepted : StatusCodes.Status200OK).ConfigureAwait(false);
    }

    /// <summary>The folder a namespace means by a name.</summary>
    private (string Path, FolderPlace Place) Find(string ns, string name)
    {
        if (root is null)
            throw DocentException.Conflicting("no_folders", $"This server has no folders: the setting {ServerSettings.FoldersName} says where they are. Upload the files instead.", "folder");
        var parts = name.Split('/');
        if (name.Length > DocentLimits.MaxDocumentNameLength || Path.IsPathRooted(name) || name.Contains('\\') || name.Any(char.IsControl) || (name != "." && parts.Any(p => p is "" or "." or "..")))
            throw Outside(name);

        // By its listed name: some file systems take 'T1' for 't1', and those are two namespaces.
        var own = Directory.Exists(root) ? Directory.EnumerateDirectories(root).FirstOrDefault(d => Path.GetFileName(d) == ns) : null;
        if (own is null) throw NotThere(name);
        var real = FolderScan.RealPath(own);
        var path = name == "." ? own : Path.Combine(own, Path.Combine(parts));
        try
        {
            if (!FolderScan.IsWithin(FolderScan.RealPath(path), real)) throw Outside(name);
        }
        catch (IOException)
        {
            throw Outside(name);
        }

        return Directory.Exists(path) ? (path, new FolderPlace(real, name)) : throw NotThere(name);
    }

    private static DocentException Outside(string name) => DocentException.Invalid("folder_outside",
        $"The folder {JsonSerializer.Serialize(name, Wire.Json)} is not one this key may name. Give the path of a folder below the one of your namespace, with '/' and without '..'; links may not lead out of it.", "folder");

    private static DocentException NotThere(string name) => DocentException.Invalid("folder_not_found",
        $"There is no folder {JsonSerializer.Serialize(name, Wire.Json)} for your namespace on the server. Nothing was changed.", "folder");
}
