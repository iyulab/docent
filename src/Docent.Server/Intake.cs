using System.Text.Json;
using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>What came of an uploaded file.</summary>
internal sealed record UploadResult(PutOutcome Outcome, string? Problem);

/// <summary>A file whose text is stored and has to come into the index.</summary>
internal sealed record StoredUpload(UploadRow Row, CollectionRow Collection, WrittenDocument Written, string? Reason, long Started);

/// <summary>
/// Brings uploaded files into their collections, in the background. Namespaces take turns, and one of them never has as many
/// files underway as there are workers, so that a large folder of one does not keep the single file of another waiting. A
/// worker only reads: while the model works on what is stored, it reads for somebody else. What was accepted survives a stop
/// of the server at any moment: it goes on where it was.
/// </summary>
internal sealed class Intake : IAsyncDisposable
{
    /// <summary>How often the server itself may fail on a file, without being stopped by it, before it gives the file up.</summary>
    private const int MaxFailures = 3;

    /// <summary>How often a file may be begun without an end before it has to wait.</summary>
    private const int FreeAttempts = 3;

    /// <summary>For how many files underway, for each worker, a namespace may still have several of its own.</summary>
    private const int Crowd = 4;

    private static readonly TimeSpan KeepResults = TimeSpan.FromMinutes(10), Idle = TimeSpan.FromSeconds(10), LongestPause = TimeSpan.FromMinutes(5);

    private readonly LocalInstance _instance;
    private readonly UploadStore _uploads;
    private readonly FoldersInStep _inStep;
    private readonly int _workers;
    private readonly ServerLog _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _claiming = new(1);

    /// <summary>One at a time for a document's name, so that a deletion and a file on its way do not cross.</summary>
    private readonly OneAtATime<(string Uid, string Name)> _names = new();

    /// <summary>For each namespace, how many files are underway, from being taken until they are done.</summary>
    private readonly Dictionary<string, (int Underway, long LastServed)> _namespaces = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, bool> _loading = new();
    private Task _running = Task.CompletedTask;
    private TaskCompletionSource _changed = NewSignal();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly long _started = Environment.TickCount64;
    private long _served;
    private long _filesRead;

    public Intake(LocalInstance instance, UploadStore uploads, FoldersInStep inStep, int workers, ServerLog log) => (_instance, _uploads, _inStep, _workers, _log) = (instance, uploads, inStep, workers, log);

    /// <summary>How many files were read since the server started.</summary>
    public long FilesRead => Interlocked.Read(ref _filesRead);

    /// <summary>Takes up what was left, and starts working.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var stored = await _uploads.ResumeAsync(ct).ConfigureAwait(false);
        foreach (var row in stored)
        {
            _namespaces[row.Namespace] = (_namespaces.GetValueOrDefault(row.Namespace).Underway + 1, 0);
            Load(() => GoOnAsync(row, _stop.Token), row);
        }

        _running = Task.WhenAll([
            Task.Run(() => CareAsync(_stop.Token), CancellationToken.None),
            .. Enumerable.Range(0, _workers).Select(_ => Task.Run(() => WorkAsync(_stop.Token), CancellationToken.None)),
        ]);
    }

    /// <summary>Accepts a file. When this returns, it is safe.</summary>
    public async Task<string> AcceptAsync(CollectionRow collection, string name, string attributes, byte[] content, CancellationToken ct)
    {
        var id = await _uploads.AddAsync(collection.Uid, collection.Namespace, name, attributes, content, ct).ConfigureAwait(false);
        Signal();
        return id;
    }

    /// <summary>Waits until a file is done, at most so long; null when it was taken back.</summary>
    public async Task<UploadRow?> WaitAsync(string uid, string id, TimeSpan longest, CancellationToken ct)
    {
        var until = DateTime.UtcNow + longest;
        while (true)
        {
            // The signal is taken first, so that nothing that happens after the look is missed.
            var changed = Volatile.Read(ref _changed).Task;
            var row = await _uploads.FindAsync(uid, id, ct).ConfigureAwait(false);
            var left = until - DateTime.UtcNow;
            if (row is null or { State: UploadState.Done } || left <= TimeSpan.Zero) return row;
            await Task.WhenAny(changed, Task.Delay(left, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    public static UploadResult ResultOf(UploadRow row) => JsonSerializer.Deserialize<UploadResult>(row.Result!, Wire.Json)!;

    /// <summary>Deletes a document, stored or still on its way; false when it was neither.</summary>
    public async Task<bool> DeleteAsync(CollectionRow collection, string name, CancellationToken ct)
    {
        using (await _names.EnterAsync((collection.Uid, name), ct).ConfigureAwait(false))
        {
            var open = await _uploads.RemoveAsync(collection.Uid, name, ct).ConfigureAwait(false);
            var stored = await _instance.DeleteDocumentAsync(collection, name, ct).ConfigureAwait(false);
            Signal();
            return open || stored;
        }
    }

    /// <summary>Deletes a collection with what is on its way into it. A file being read finds it gone.</summary>
    public async Task DeleteCollectionAsync(CollectionRow collection, string? confirm, CancellationToken ct)
    {
        await _instance.DeleteCollectionAsync(collection.Namespace, collection.Name, confirm, ct).ConfigureAwait(false);
        await _uploads.RemoveAsync(collection.Uid, null, ct).ConfigureAwait(false);
        Signal();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
        await Task.WhenAll(_loading.Keys).ConfigureAwait(false);
        _stop.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Wakes whoever waits for work or for a result.</summary>
    private void Signal() => Interlocked.Exchange(ref _changed, NewSignal()).TrySetResult();

    private async Task WorkAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var changed = Volatile.Read(ref _changed).Task;
            try
            {
                if (await ClaimAsync(stop).ConfigureAwait(false) is var (row, content))
                {
                    await HandleAsync(row, content, stop).ConfigureAwait(false);
                    continue;
                }

                await Task.WhenAny(changed, Task.Delay(Idle, stop)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (DocentException)
            {
                // The store is down. What is in line stays there.
                await PauseAsync(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes the next file: of the namespace that was served longest ago, unless it has as many underway as it may have.</summary>
    private async Task<(UploadRow Row, byte[] Content)?> ClaimAsync(CancellationToken ct)
    {
        await _claiming.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // What is being loaded is held in memory, so a second file of a namespace also depends on how many there are in all.
            var most = _namespaces.Values.Sum(n => n.Underway) < Crowd * _workers ? Math.Max(1, _workers - 1) : 1;
            var next = (await _uploads.ListNextAsync(AllowedAttempts(), ct).ConfigureAwait(false))
                .Where(row => _namespaces.GetValueOrDefault(row.Namespace).Underway < most)
                .OrderBy(row => _namespaces.GetValueOrDefault(row.Namespace).LastServed).ThenBy(row => row.Id, StringComparer.Ordinal);
            foreach (var row in next)
            {
                if (await _uploads.BeginAsync(row.Id, ct).ConfigureAwait(false) is not { } content) continue;
                _namespaces[row.Namespace] = (_namespaces.GetValueOrDefault(row.Namespace).Underway + 1, ++_served);
                return (row with { Attempts = row.Attempts + 1 }, content);
            }

            return null;
        }
        finally
        {
            _claiming.Release();
        }
    }

    /// <summary>
    /// A file during which the server stopped again and again waits, longer each time, until the server has run for a while.
    /// It is not given up: stops may have nothing to do with it. But if they do, there is time for everybody else.
    /// </summary>
    private int AllowedAttempts() => FreeAttempts + (int)Math.Log2(1 + ((Environment.TickCount64 - _started) / 10_000.0));

    /// <summary>Reads a file and stores its text. The worker is free then; what is left is up to the model.</summary>
    private async Task HandleAsync(UploadRow row, byte[] content, CancellationToken stop)
    {
        StoredUpload? stored = null;
        try
        {
            stored = await StoreAsync(row, content, stop).ConfigureAwait(false);
        }
        finally
        {
            if (stored is null) await LeaveAsync(row).ConfigureAwait(false);
        }

        if (stored is not null) Load(() => LoadAsync(stored, stop), row);
    }

    /// <summary>Null when nothing of the file is left to do now: it is gone, or back in line.</summary>
    private async Task<StoredUpload?> StoreAsync(UploadRow row, byte[] content, CancellationToken stop)
    {
        var started = Environment.TickCount64;
        CollectionRow? collection = null;
        try
        {
            collection = await CollectionAsync(row, stop).ConfigureAwait(false);
            if (collection is null)
            {
                await _uploads.RemoveAsync(row.CollectionUid, null, stop).ConfigureAwait(false);
                return null;
            }

            // A file that was begun before and has no end was being read when the server stopped.
            Interlocked.Increment(ref _filesRead);
            var extraction = _failures.GetValueOrDefault(row.Id) >= MaxFailures ? Extraction.Unreadable(DocumentReason.Damaged, $"docent failed on it {MaxFailures} times")
                : row.Attempts > 1 ? await ReadingApart.ReadAsync(row.Name, content, stop).ConfigureAwait(false)
                : await _instance.ReadFileAsync(row.Name, content, stop).ConfigureAwait(false);
            using (await _names.EnterAsync((row.CollectionUid, row.Name), stop).ConfigureAwait(false))
            {
                if (await _uploads.FindAsync(row.CollectionUid, row.Id, stop).ConfigureAwait(false) is null) return null;
                var written = await _instance.StoreFileAsync(collection, row.Name, content, extraction, row.Attributes, stop).ConfigureAwait(false);
                await _uploads.StoredAsync(row.Id, stop).ConfigureAwait(false);
                return new StoredUpload(row, collection, written, extraction.Reason, started);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The next start puts it back in line; stopping in order is not the file's fault.
            await TryAsync(() => _uploads.RequeueAsync(row.Id, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (DocentException e) when (e.Kind == DocentErrorKind.NotFound)
        {
            await TryAsync(() => _uploads.RemoveAsync(row.CollectionUid, null, stop)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.FileFailed(row.Namespace, collection?.Name ?? "", row.Name, e);
            if (e is not DocentException) _failures.AddOrUpdate(row.Id, 1, (_, times) => times + 1);
            await PauseAsync(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
            await TryAsync(() => _uploads.RequeueAsync(row.Id, CancellationToken.None)).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Loads a stored file beside the workers, for as long as it takes.</summary>
    private void Load(Func<Task> work, UploadRow row)
    {
        var loading = Task.Run(async () =>
        {
            Turns.WorkFor(row.Namespace);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                await LeaveAsync(row).ConfigureAwait(false);
            }
        }, CancellationToken.None);
        _loading[loading] = true;
        loading.ContinueWith(done => _loading.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Notes that a file is not underway any more, and wakes whoever waits for its place or for its result.</summary>
    private async Task LeaveAsync(UploadRow row)
    {
        await _claiming.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _namespaces[row.Namespace] = _namespaces[row.Namespace] with { Underway = _namespaces[row.Namespace].Underway - 1 };
        _claiming.Release();
        Signal();
    }

    /// <summary>
    /// Brings a stored document into the index, and notes what came of it. When the model fails, the document stays stored
    /// and is tried again by <see cref="CareAsync"/>; when the store does, this goes on once it is back.
    /// </summary>
    private async Task LoadAsync(StoredUpload stored, CancellationToken stop)
    {
        var (row, collection, written, reason, started) = stored;
        string? problem = null;
        for (var failures = 0; ;)
        {
            try
            {
                if (failures < MaxFailures && written.IndexedVersion != written.Version)
                    problem = (await _instance.Core.Documents.LoadAsync(collection, [written.Id], stop).ConfigureAwait(false)).GetValueOrDefault(written.Id);
                await _uploads.FinishAsync(row.Id, JsonSerializer.Serialize(new UploadResult(written.Outcome, problem), Wire.Json), stop).ConfigureAwait(false);
                var outcome = reason is not (null or DocumentReason.Partial) ? $"not_readable ({reason})" : problem is null ? "searchable" : $"stored, not searchable yet ({problem})";
                _log.FileDone(row.Namespace, collection.Name, row.Name, outcome, Environment.TickCount64 - started);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The next start goes on with it.
                return;
            }
            catch (DocentException e) when (e.Kind == DocentErrorKind.NotFound)
            {
                await TryAsync(() => _uploads.RemoveAsync(row.CollectionUid, null, stop)).ConfigureAwait(false);
                return;
            }
            catch (Exception e)
            {
                _log.LoadFailed(row.Namespace, collection.Name, row.Name, e);
                if (e is not DocentException && ++failures == MaxFailures) problem = $"docent failed on it {MaxFailures} times";
                await PauseAsync(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Finishes what was stored but not indexed when the server stopped. The file is gone by then, and need not be read again.</summary>
    private async Task GoOnAsync(UploadRow row, CancellationToken stop)
    {
        var started = Environment.TickCount64;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (await CollectionAsync(row, stop).ConfigureAwait(false) is { } collection && await _instance.Core.Documents.Store.FindAsync(row.CollectionUid, row.Name, stop).ConfigureAwait(false) is { } document)
                    await LoadAsync(new StoredUpload(row, collection, new WrittenDocument(document.Id, document.Version, document.Version == 1 ? PutOutcome.Created : PutOutcome.Replaced, document.IndexedVersion), document.Reason, started), stop).ConfigureAwait(false);
                else
                    await _uploads.RemoveAsync(row.CollectionUid, row.Name, stop).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is DocentException or OperationCanceledException)
            {
                // The store is down.
                await PauseAsync(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Now and then: loads what lags behind, with longer pauses while that does not help, and tidies up.</summary>
    private async Task CareAsync(CancellationToken stop)
    {
        var pause = TimeSpan.FromSeconds(5);
        while (!stop.IsCancellationRequested)
        {
            await PauseAsync(pause, stop).ConfigureAwait(false);
            await TryAsync(async () =>
            {
                await _uploads.TidyAsync(DateTimeOffset.UtcNow - KeepResults, stop).ConfigureAwait(false);
                if ((await _instance.SyncStatusAsync(null, stop).ConfigureAwait(false)).IsInSync)
                {
                    pause = TimeSpan.FromSeconds(5);
                    return;
                }

                pause = (await _instance.Core.ReconcileAsync(stop, _inStep.Has).ConfigureAwait(false)).Problem is null ? TimeSpan.FromSeconds(5) : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LongestPause.Ticks));
            }).ConfigureAwait(false);
        }
    }

    private async Task<CollectionRow?> CollectionAsync(UploadRow row, CancellationToken ct) =>
        (await _instance.Core.Store.ListCollectionsAsync(row.Namespace, ct).ConfigureAwait(false)).FirstOrDefault(c => c.Uid == row.CollectionUid);

    private static async Task PauseAsync(TimeSpan pause, CancellationToken stop) => await Task.Delay(pause, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    /// <summary>Does something that may fail while the store is down; it is done again later.</summary>
    private static async Task TryAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception e) when (e is DocentException or OperationCanceledException)
        {
            // See above.
        }
    }
}
