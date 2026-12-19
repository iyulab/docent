namespace Docent.Core;

/// <summary>
/// Brings the index up to the store's version, for one kind of item. Each item is loaded by one holder of its lease at a time, outside
/// any transaction, so that the version recorded as indexed is the version the index holds.
/// </summary>
internal sealed class IndexLoader(IIndexedItems items, ISearchIndex index, IEmbedder embedder, LoaderTiming timing)
{
    private const int GroupSize = 32;
    private const int EmbeddingBatch = 32;

    /// <summary>Loads the given items at their latest version; what remains behind is returned with the reason.</summary>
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
    /// Deletes an item from the index and then from the store, under the same lease that loading takes: an item
    /// whose deletion was interrupted is still there, lagging, to be deleted or loaded again.
    /// </summary>
    public async Task<bool> DeleteAsync(ItemKey key, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (waiting.Elapsed <= timing.Wait)
        {
            switch (await items.LeaseForDeletionAsync(key, owner, timing.Lease, ct).ConfigureAwait(false))
            {
                case null:
                    return false;
                case true:
                    try
                    {
                        await index.DeleteAsync(key, ct).ConfigureAwait(false);
                        if (await items.DeleteLeasedAsync(key, owner, ct).ConfigureAwait(false)) return true;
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

        throw DocentException.NotAvailable(Noun + "_busy", $"The {Noun} '{key.Id}' is being loaded by somebody else, so it could not be deleted yet.", subject: key.Id);
    }

    private async Task<DocentException?> LoadGroupAsync(string uid, string[] group, Dictionary<string, string> problems, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        var remaining = new HashSet<string>(group, StringComparer.Ordinal);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (remaining.Count > 0)
        {
            var leased = await items.LeaseAsync(uid, remaining, owner, timing.Lease, ct).ConfigureAwait(false);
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
            remaining.IntersectWith(await items.StillLaggingAsync(uid, remaining, ct).ConfigureAwait(false));
            if (remaining.Count == 0) break;
            if (waiting.Elapsed > timing.Wait)
            {
                foreach (var id in remaining) problems[id] = $"Another process is loading the {Noun} and has not finished.";
                break;
            }

            await Task.Delay(timing.Poll, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task LoadLeasedAsync(string uid, string owner, IReadOnlyList<LeasedItem> leased, HashSet<string> remaining, Dictionary<string, string> problems, CancellationToken ct)
    {
        var parts = leased.SelectMany(item => item.Parts.Select(part => (Item: item.Key.Id, Part: part))).ToArray();
        var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var batch in parts.Chunk(EmbeddingBatch))
        {
            // Many batches take long; the leases are kept alive in between.
            if (vectors.Count > 0) await items.RenewAsync(uid, [.. leased.Select(l => l.Key.Id)], owner, timing.Lease, ct).ConfigureAwait(false);
            await EmbedAsync(batch, vectors, problems, ct).ConfigureAwait(false);
        }

        foreach (var item in leased.Where(l => problems.ContainsKey(l.Key.Id))) remaining.Remove(item.Key.Id);
        var embedded = leased.Where(l => !problems.ContainsKey(l.Key.Id)).ToArray();
        if (embedded.Length == 0) return;

        // The model may have taken long. Whoever lost the lease must not touch the index.
        var held = (await items.RenewAsync(uid, [.. embedded.Select(l => l.Key.Id)], owner, timing.Lease, ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var ready = embedded.Where(l => held.Contains(l.Key.Id)).ToArray();
        if (ready.Length == 0) return;
        await index.ReplaceAsync([.. ready.Select(l => new IndexEntry(l.Key, [.. l.Parts.Select(p => (p, vectors[p.Id]))], Rules.FromJson(l.Attributes)))], ct).ConfigureAwait(false);
        foreach (var item in ready)
        {
            switch (await items.CompleteLoadAsync(item.Key, owner, item.Version, ct).ConfigureAwait(false))
            {
                case LoadEnd.Recorded:
                    remaining.Remove(item.Key.Id);
                    break;
                case LoadEnd.Gone:
                    await index.DeleteAsync(item.Key, ct).ConfigureAwait(false);

                    // An item put again under the same ID meanwhile may have lost its entry to the line above.
                    if (!await items.MarkNotIndexedAsync(item.Key, ct).ConfigureAwait(false)) remaining.Remove(item.Key.Id);
                    break;
            }
        }
    }

    private async Task EmbedAsync(IReadOnlyList<(string Item, ItemPart Part)> parts, Dictionary<string, float[]> vectors, Dictionary<string, string> problems, CancellationToken ct)
    {
        try
        {
            var answer = await embedder.EmbedRecordsAsync([.. parts.Select(p => p.Part.Text)], ct).ConfigureAwait(false);
            for (var i = 0; i < parts.Count; i++) vectors[parts[i].Part.Id] = answer[i];
        }
        catch (DocentException e) when (e.Rule == EmbeddingRefused)
        {
            // One text the model will not take must not hold back the other items.
            if (parts.Count == 1) problems[parts[0].Item] = e.Message;
            else
                foreach (var part in parts)
                    if (!problems.ContainsKey(part.Item)) await EmbedAsync([part], vectors, problems, ct).ConfigureAwait(false);
        }
    }

    private string Noun => items.Kind.ToString().ToLowerInvariant();

    private async Task ReleaseAsync(string uid, string owner)
    {
        try
        {
            await items.ReleaseAsync(uid, owner, CancellationToken.None).ConfigureAwait(false);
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
