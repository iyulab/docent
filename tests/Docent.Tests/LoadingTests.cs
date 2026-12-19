using Docent.Core;
using Docent.Embeddings;
using Docent.Storage;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteLoading : LoadingTests
{
    private readonly SqliteStore _store = new();

    private protected override Task<SqlDialect> DialectAsync() => Task.FromResult<SqlDialect>(new SqliteDialect(_store.Folder));

    public override ValueTask DisposeAsync() => _store.DisposeAsync();
}

public sealed class PostgresLoading(PostgresServer server) : LoadingTests
{
    private readonly PostgresStore _store = new(server);

    private protected override async Task<SqlDialect> DialectAsync()
    {
        var connection = ConnectionInfo.Parse(await _store.PlaceAsync());
        return new PostgresDialect(connection.DriverItems, connection.SchemaName);
    }

    public override ValueTask DisposeAsync() => _store.DisposeAsync();
}

/// <summary>
/// Failures of the index and races between loaders, made behind the core's inner boundary because docent offers no
/// public place to make them. The store is real.
/// </summary>
public abstract class LoadingTests : IAsyncLifetime
{
    private static readonly LoaderTiming Quick = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));

    private readonly FakeIndex _index = new();

    private protected abstract Task<SqlDialect> DialectAsync();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public abstract ValueTask DisposeAsync();

    [Fact]
    public async Task A_failing_index_leaves_the_record_stored_and_retryable()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        _index.Fails = true;

        var put = Assert.Single(await core.PutAsync(c, [new DocentRecord("a", "one")], default));

        Assert.Equal((1, IndexState.NotIndexed, true), (put.Version, put.Index, put.IsRetryable));
        Assert.Equal("one", (await core.GetAsync(c, "a", default))!.Text);
        _index.Fails = false;
        put = Assert.Single(await core.PutAsync(c, [new DocentRecord("a", "one")], default));
        Assert.Equal((1, PutOutcome.Unchanged, IndexState.Current), (put.Version, put.Outcome, put.Index));
        Assert.Equal("one", _index.Texts["a"]);
    }

    [Fact]
    public async Task A_version_that_arrives_during_a_load_is_loaded_too()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        Task<IReadOnlyList<PutResult>>? second = null;
        _index.OnceAfterReplace = async () =>
        {
            second = core.PutAsync(c, [new DocentRecord("a", "two")], default);
            while ((await core.GetAsync(c, "a", default))!.Version < 2) await Task.Delay(5);
        };

        await core.PutAsync(c, [new DocentRecord("a", "one")], default);
        var last = Assert.Single(await second!);

        Assert.Equal((2, IndexState.Current), (last.Version, last.Index));
        Assert.Equal("two", _index.Texts["a"]);
        Assert.True((await core.SyncStatusAsync(null, default)).IsInSync);
    }

    [Fact]
    public async Task A_loader_that_lost_its_lease_cannot_leave_an_old_text_behind()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);

        // The first loader stalls for longer than its lease just before writing; another one loads version 2
        // meanwhile; then the first one's late write lands on top.
        _index.OnceBeforeReplace = async () =>
        {
            await Task.Delay(1500);
            Assert.Equal(IndexState.Current, Assert.Single(await core.PutAsync(c, [new DocentRecord("a", "two")], default)).Index);
        };

        await core.PutAsync(c, [new DocentRecord("a", "one")], default);

        Assert.Equal("two", _index.Texts["a"]);
        Assert.Equal(IndexState.Current, (await core.GetAsync(c, "a", default))!.Index);
    }

    [Fact]
    public async Task A_record_left_by_a_loader_that_died_is_taken_over_when_its_lease_expires()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        _index.Fails = true;
        await core.PutAsync(c, [new DocentRecord("a", "one")], default);
        _index.Fails = false;
        Assert.Single(await core.Store.Records.LeaseAsync(c.Uid, ["a"], "dead", TimeSpan.FromMilliseconds(300), default));
        Assert.Empty(await core.Store.Records.LeaseAsync(c.Uid, ["a"], "early", TimeSpan.FromMinutes(1), default));
        await Task.Delay(400);
        Assert.Equal(1, (await core.SyncStatusAsync(c, default)).ExpiredLeases);

        Assert.True((await core.ReconcileAsync(default)).Status.IsInSync);

        Assert.Equal("one", _index.Texts["a"]);
    }

    [Fact]
    public async Task A_record_deleted_during_its_load_leaves_no_entry()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        Task<bool>? deletion = null;
        _index.OnceBeforeReplace = async () =>
        {
            deletion = core.DeleteAsync(c, "a", default);
            await Task.Delay(100);
            Assert.False(deletion.IsCompleted);
        };

        await core.PutAsync(c, [new DocentRecord("a", "one")], default);

        Assert.True(await deletion!);
        Assert.Empty(_index.Texts);
        Assert.Null(await core.GetAsync(c, "a", default));
    }

    [Fact]
    public async Task A_collection_deleted_during_a_load_leaves_no_entry()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        _index.OnceBeforeReplace = () => core.DeleteCollectionAsync("default", "c", "c", default);

        await core.PutAsync(c, [new DocentRecord("a", "one")], default);

        Assert.Empty(_index.Texts);
        Assert.True((await core.SyncStatusAsync(null, default)).IsInSync);
    }

    [Fact]
    public async Task A_record_whose_index_entry_cannot_be_removed_is_not_half_deleted()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        await core.PutAsync(c, [new DocentRecord("a", "one")], default);
        _index.Fails = true;

        await Assert.ThrowsAsync<DocentException>(() => core.DeleteAsync(c, "a", default));

        Assert.NotNull(await core.GetAsync(c, "a", default));
        _index.Fails = false;
        Assert.True(await core.DeleteAsync(c, "a", default));
        Assert.Empty(_index.Texts);
    }

    [Fact]
    public async Task A_collection_is_deleted_even_when_the_index_cannot_follow()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        await core.PutAsync(c, [new DocentRecord("a", "one")], default);
        _index.Fails = true;

        await core.DeleteCollectionAsync("default", "c", "c", default);

        Assert.Equal(1, (await core.SyncStatusAsync(null, default)).PendingPurges);
        _index.Fails = false;
        Assert.True((await core.ReconcileAsync(default)).Status.IsInSync);
        Assert.Empty(_index.Texts);
    }

    [Fact]
    public async Task What_the_index_proposes_is_checked_against_the_store()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        await core.PutAsync(c, [new DocentRecord("a", "one")], default);
        _index.Texts["ghost"] = "a record the store does not have";

        var result = await core.SearchAsync(c, new SearchRequest("one"), default);

        Assert.Equal("a", Assert.Single(result.Hits).Id);
        Assert.Equal((2, 1), (result.Explanation.Candidates, result.Explanation.Accepted));
    }

    [Fact]
    public async Task An_instance_from_a_newer_docent_is_refused()
    {
        await using (var core = await CoreAsync())
            await core.Store.WriteFactsAsync(core.Facts with { Format = InstanceFacts.CurrentFormat + 1 }, default);

        await using var store = new SqlRecordStore(await DialectAsync());
        var refusal = await Assert.ThrowsAsync<DocentException>(() => store.ReadFactsAsync(default));

        Assert.Equal((DocentErrorKind.Conflict, "instance_format_too_new"), (refusal.Kind, refusal.Rule));
    }

    private async Task<RecordCore> CoreAsync()
    {
        var embedder = new DeterministicEmbedder(16);
        var store = new SqlRecordStore(await DialectAsync());
        var facts = new InstanceFacts(InstanceFacts.CurrentFormat, InstanceFacts.Ready, embedder.Space, new InstanceLimits(1000, 100, 100, 100));
        await store.WriteFactsAsync(facts, default);
        return new RecordCore(store, _index, embedder, facts, Quick);
    }

    private static async Task<CollectionRow> CollectionAsync(RecordCore core) => (await core.EnsureAsync("default", "c", null, [], default)).Row;

    /// <summary>An index that remembers texts and can be made to fail or stall.</summary>
    private sealed class FakeIndex : ISearchIndex
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, string> Texts { get; } = new();

        public bool Fails { get; set; }

        public Func<Task>? OnceBeforeReplace { get; set; }

        public Func<Task>? OnceAfterReplace { get; set; }

        public Task ProvisionAsync(CancellationToken ct) => Task.CompletedTask;

        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task ReplaceAsync(IReadOnlyList<IndexEntry> entries, CancellationToken ct)
        {
            Check();
            if (OnceBeforeReplace is { } before)
            {
                OnceBeforeReplace = null;
                await before();
            }

            foreach (var entry in entries) Texts[entry.Key.Id] = string.Join("\n", entry.Parts.Select(p => p.Part.Text));
            if (OnceAfterReplace is { } after)
            {
                OnceAfterReplace = null;
                await after();
            }
        }

        public Task DeleteAsync(ItemKey key, CancellationToken ct)
        {
            Check();
            Texts.TryRemove(key.Id, out _);
            return Task.CompletedTask;
        }

        public Task PurgeAsync(string collectionUid, CancellationToken ct)
        {
            Check();
            Texts.Clear();
            return Task.CompletedTask;
        }

        public Task<Legs> SearchAsync(ItemKind kind, string collectionUid, string query, float[] vector, SortedDictionary<string, string[]>? conditions, IReadOnlyCollection<string>? onlyIds, int depth, CancellationToken ct) =>
            Task.FromResult(new Legs([.. Texts.Keys.Select(id => new Candidate(id, 1))], []));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Check()
        {
            if (Fails) throw DocentException.NotAvailable("index_unavailable", "The index is down.");
        }
    }
}
