namespace Docent.Core;

/// <summary>
/// Brings the index up to the store's version. Each record is loaded by one holder of its lease at a time, outside
/// any transaction, so that the version recorded as indexed is the version the index holds.
/// </summary>
internal sealed class IndexLoader(IRecordStore store, ISearchIndex index, IEmbedder embedder, LoaderTiming timing)
{
    private const int GroupSize = 32;

    /// <summary>Loads the given records at their latest version; what remains behind is returned with the reason.</summary>
    public async Task<IReadOnlyDictionary<string, string>> LoadAsync(string uid, IEnumerable<string> ids, CancellationToken ct)
    {
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        DocentException? outage = null;
        foreach (var group in ids.Chunk(GroupSize))
        {
            // Once a dependency is down it is not asked again for every remaining group.
            if (outage is null) outage = await LoadGroupAsync(uid, group, problems, ct).ConfigureAwait(false);
            else foreach (var id in group) problems[id] = outage.Message;
        }

        return problems;
    }

    /// <summary>
    /// Deletes a record from the index and then from the store, under the same lease that loading takes: a record
    /// whose deletion was interrupted is still there, lagging, to be deleted or loaded again.
    /// </summary>
    public async Task<bool> DeleteAsync(RecordKey key, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (waiting.Elapsed <= timing.Wait)
        {
            switch (await store.LeaseForDeletionAsync(key, owner, timing.Lease, ct).ConfigureAwait(false))
            {
                case null:
                    return false;
                case true:
                    try
                    {
                        await index.DeleteAsync(key, ct).ConfigureAwait(false);
                        if (await store.DeleteLeasedAsync(key, owner, ct).ConfigureAwait(false)) return true;
                    }
                    catch
                    {
                        await ReleaseAsync(key.CollectionUid, owner).ConfigureAwait(false);
                        throw;
                    }

                    break;
            }

            await Task.Delay(timing.Poll, ct).ConfigureAwait(false);
        }

        throw DocentException.NotAvailable("record_busy", $"The record '{key.Id}' is being loaded by somebody else, so it could not be deleted yet.", subject: key.Id);
    }

    private async Task<DocentException?> LoadGroupAsync(string uid, string[] group, Dictionary<string, string> problems, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        var remaining = new HashSet<string>(group, StringComparer.Ordinal);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (remaining.Count > 0)
        {
            var leased = await store.LeaseAsync(uid, remaining, owner, timing.Lease, ct).ConfigureAwait(false);
            if (leased.Count > 0)
            {
                try
                {
                    await LoadLeasedAsync(uid, owner, leased, remaining, problems, ct).ConfigureAwait(false);
                }
                catch (DocentException e) when (e.Kind == DocentErrorKind.Unavailable)
                {
                    foreach (var id in remaining) problems[id] = e.Message;
                    return e;
                }
                finally
                {
                    // What was loaded has given its lease back. The rest failed or was cancelled; a lease that cannot
                    // be released expires.
                    if (leased.Any(l => remaining.Contains(l.Key.Id) || problems.ContainsKey(l.Key.Id))) await ReleaseAsync(uid, owner).ConfigureAwait(false);
                }

                waiting.Restart();
                continue;
            }

            // Somebody else is loading what remains, or has just finished.
            foreach (var id in remaining.ToArray())
            {
                var row = (await store.ReadAsync(uid, [id], ct).ConfigureAwait(false)).SingleOrDefault();
                if (row is null || row.Index == IndexState.Current) remaining.Remove(id);
            }

            if (remaining.Count == 0) break;
            if (waiting.Elapsed > timing.Wait)
            {
                foreach (var id in remaining) problems[id] = "Another process is loading the record and has not finished.";
                break;
            }

            await Task.Delay(timing.Poll, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task LoadLeasedAsync(string uid, string owner, IReadOnlyList<LeasedRecord> leased, HashSet<string> remaining, Dictionary<string, string> problems, CancellationToken ct)
    {
        var vectors = await EmbedAsync(leased, problems, ct).ConfigureAwait(false);
        foreach (var record in leased.Where(r => !vectors.ContainsKey(r.Key.Id))) remaining.Remove(record.Key.Id);
        if (vectors.Count == 0) return;

        // The model may have taken long. Whoever lost the lease must not touch the index.
        var held = (await store.RenewAsync(uid, vectors.Keys, owner, timing.Lease, ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var ready = leased.Where(r => held.Contains(r.Key.Id)).ToArray();
        if (ready.Length == 0) return;
        await index.ReplaceAsync([.. ready.Select(r => new IndexEntry(r.Key, r.Text, vectors[r.Key.Id], Rules.FromJson(r.Attributes)))], ct).ConfigureAwait(false);
        foreach (var record in ready)
        {
            switch (await store.CompleteLoadAsync(record.Key, owner, record.Version, ct).ConfigureAwait(false))
            {
                case LoadEnd.Recorded:
                    remaining.Remove(record.Key.Id);
                    break;
                case LoadEnd.Gone:
                    await index.DeleteAsync(record.Key, ct).ConfigureAwait(false);

                    // A record put again under the same ID meanwhile may have lost its entry to the line above.
                    if (!await store.MarkNotIndexedAsync(record.Key, ct).ConfigureAwait(false)) remaining.Remove(record.Key.Id);
                    break;
            }
        }
    }

    private async Task<Dictionary<string, float[]>> EmbedAsync(IReadOnlyList<LeasedRecord> records, Dictionary<string, string> problems, CancellationToken ct)
    {
        var result = new Dictionary<string, float[]>(StringComparer.Ordinal);
        try
        {
            var vectors = await embedder.EmbedRecordsAsync([.. records.Select(r => r.Text)], ct).ConfigureAwait(false);
            for (var i = 0; i < records.Count; i++) result[records[i].Key.Id] = vectors[i];
        }
        catch (DocentException e) when (e.Rule == EmbeddingRefused)
        {
            // One text the model will not take must not hold back the others.
            if (records.Count == 1) problems[records[0].Key.Id] = e.Message;
            else
                foreach (var record in records)
                    foreach (var (id, vector) in await EmbedAsync([record], problems, ct).ConfigureAwait(false))
                        result[id] = vector;
        }

        return result;
    }

    private async Task ReleaseAsync(string uid, string owner)
    {
        try
        {
            await store.ReleaseAsync(uid, owner, CancellationToken.None).ConfigureAwait(false);
        }
        catch (DocentException)
        {
            // The store is down as well; the lease expires.
        }
    }

    /// <summary>The rule of a failure that concerns the text, not the model's availability.</summary>
    internal const string EmbeddingRefused = "embedding_refused";
}

/// <summary>How long leases last and how long to wait for another holder.</summary>
internal sealed record LoaderTiming(TimeSpan Lease, TimeSpan Wait, TimeSpan Poll)
{
    public static LoaderTiming Default { get; } = new(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50));
}
