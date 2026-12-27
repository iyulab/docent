using Docent.Core;
using Docent.Embeddings;
using Docent.Storage;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteLoading : LoadingTests
{
    private readonly SqliteStore _store = new();

    private protected override Store Store => _store;

    private protected override Task<SqlDialect> DialectAsync() => Task.FromResult<SqlDialect>(new SqliteDialect(_store.Folder));

    /// <summary>The files of the index are the engine's own, and not looked at here.</summary>
    [Fact]
    public async Task What_was_deleted_or_replaced_leaves_the_records_file_and_its_log_while_the_program_runs_on()
    {
        string[] marks = [.. Enumerable.Range(0, 4).Select(_ => "marker-" + Guid.NewGuid().ToString("N"))];
        string[] Left() => [.. marks.Where(mark => Directory.GetFiles(_store.Folder, "records.db*").Where(f => !f.EndsWith("-shm", StringComparison.Ordinal)).Any(f =>
        {
            using var reader = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return reader.ReadToEnd().Contains(mark, StringComparison.Ordinal);
        }))];

        await using var docent = await Store.OpenAsync();
        var kept = await docent.Namespace("t").EnsureAsync("kept");
        var gone = await docent.Namespace("t").EnsureAsync("gone");
        await kept.PutAsync([new DocentRecord("deleted", marks[0]), new DocentRecord("replaced", marks[1]), new DocentRecord("kept", marks[3])]);
        await gone.PutAsync(new DocentRecord("r", marks[2]));
        Assert.Equal(4, Left().Length);

        await kept.DeleteAsync("deleted");
        await kept.PutAsync(new DocentRecord("replaced", "other words"));
        await docent.Namespace("t").DeleteAsync("gone", "gone");
        for (var i = 0; i < 100 && Left().Length > 1; i++) await Task.Delay(100);

        Assert.Equal([marks[3]], Left());
    }

    public override ValueTask DisposeAsync() => _store.DisposeAsync();
}

public sealed class PostgresLoading(PostgresServer server) : LoadingTests
{
    private readonly PostgresStore _store = new(server);

    private protected override Store Store => _store;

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

    private protected abstract Store Store { get; }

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

        // The first loader loses its lease just before writing, as one does whose machine was asleep; another one loads
        // version 2 meanwhile; then the first one's late write lands on top.
        _index.OnceBeforeReplace = async () =>
        {
            await using (var dialect = await DialectAsync())
            await using (var connection = await dialect.OpenAsync(default))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"UPDATE {dialect.Prefix}records SET lease_owner = NULL, lease_until = NULL";
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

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
        Assert.Single(await core.Store.Records.LeaseAsync(c.Uid, ["a"], "dead", TimeSpan.FromMinutes(1), default));
        Assert.Empty(await core.Store.Records.LeaseAsync(c.Uid, ["a"], "early", TimeSpan.FromMinutes(1), default));
        Assert.Single(await core.Store.Records.RenewAsync(c.Uid, ["a"], "dead", TimeSpan.FromMilliseconds(1), default));
        await Task.Delay(50);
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

    [Fact]
    public async Task Nothing_old_is_shown_whatever_the_index_proposes()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        await PutAsync(core, c, "첫 글. 첫 글의 둘째 문장.");
        Assert.Equal(["첫 글. 첫 글의 둘째 문장."], await TextsAsync(core, c));

        // Stored, but the index still has the old text: the document is not found, rather than by what it no longer says.
        _index.Fails = true;
        var problem = await PutAsync(core, c, "새 글");
        Assert.NotNull(problem);
        Assert.Empty(await TextsAsync(core, c));
        Assert.Equal((1, 0), ((await core.Documents.CountsAsync(c, default)).Lagging, (await core.Documents.CountsAsync(c, default)).Searchable));

        // Once the index has the new text, the old proposals are still turned down.
        _index.Fails = false;
        Assert.Equal((0, null), ((await core.ReconcileAsync(default)).Status.LaggingDocuments, (await core.ReconcileAsync(default)).Problem));
        Assert.Equal(["새 글"], await TextsAsync(core, c));
        await PutAsync(core, c, "");
        Assert.Empty(await TextsAsync(core, c));
        await PutAsync(core, c, "셋째 글");
        Assert.True(await core.Documents.DeleteByNameAsync(c, "d", default));
        Assert.Empty(await TextsAsync(core, c));
    }

    [Fact]
    public async Task A_document_changed_while_it_is_loaded_shows_only_its_latest_text()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        _index.OnceBeforeReplace = async () => await core.Documents.WriteAsync(c, Draft(core, "나중 글"), default);

        Assert.Null(await PutAsync(core, c, "먼저 글"));

        Assert.Equal(["나중 글"], await TextsAsync(core, c));
    }

    [Fact]
    public async Task A_slow_model_does_not_lose_the_lease()
    {
        await using var core = await CoreAsync(new Slow());
        var c = await CollectionAsync(core);
        var written = await core.Documents.WriteAsync(c, Draft(core, "느린 글"), default);
        var loading = core.Documents.LoadAsync(c, [written.Id], default);
        await Task.Delay(1500);

        Assert.Empty(await core.Store.Documents.Items.LeaseAsync(c.Uid, [written.Id], "thief", TimeSpan.FromMinutes(1), default));
        Assert.Empty(await loading);
    }

    [Fact]
    public async Task A_slow_index_does_not_lose_the_lease_of_what_it_takes_in_or_gives_up()
    {
        await using var core = await CoreAsync();
        var c = await CollectionAsync(core);
        var written = await core.Documents.WriteAsync(c, Draft(core, "긴 글"), default);
        async Task TryToSteal()
        {
            await Task.Delay(1500);
            Assert.Empty(await core.Store.Documents.Items.LeaseAsync(c.Uid, [written.Id], "thief", TimeSpan.FromMinutes(1), default));
        }

        _index.OnceBeforeReplace = TryToSteal;
        Assert.Empty(await core.Documents.LoadAsync(c, [written.Id], default));
        _index.OnceBeforeDelete = TryToSteal;
        Assert.True(await core.Documents.DeleteAsync(c, written.Id, default));

        Assert.Equal((1, 1), (_index.Replaced, _index.Deleted));
    }

    [Fact]
    public async Task A_refused_passage_holds_back_its_document_and_no_other()
    {
        await using var core = await CoreAsync(new Picky());
        var c = await CollectionAsync(core);
        var good = await core.Documents.WriteAsync(c, Draft(core, "받는 글", "good"), default);
        var bad = await core.Documents.WriteAsync(c, Draft(core, string.Join("\n", Enumerable.Range(0, 300).Select(i => i == 200 ? "거절할 글" : $"받는 글 {i}")), "bad"), default);

        var problems = await core.Documents.LoadAsync(c, [good.Id, bad.Id], default);

        Assert.Equal([bad.Id], problems.Keys);
        Assert.Equal(["good"], (await core.Documents.SearchAsync(c, new SearchRequest("글"), default)).Passages.Select(p => p.Document.Name));
    }

    [Fact]
    public async Task An_instance_of_the_first_format_gains_documents_and_keeps_its_records()
    {
        var dialect = await DialectAsync();
        await using (var docent = await Store.OpenAsync()) await (await docent.Collections.EnsureAsync("c")).PutAsync(new DocentRecord("a", "one"));
        await using (dialect)
        await using (var connection = await dialect.OpenAsync(default))
        {
            await using var command = connection.CreateCommand();
            var p = dialect.Prefix;
            command.CommandText = $"DROP TABLE {p}passages; DROP TABLE {p}documents; DROP TABLE {p}folders; DELETE FROM {p}instance WHERE name = 'max_passage_length'; UPDATE {p}instance SET value = '1' WHERE name = 'format'";
            await command.ExecuteNonQueryAsync();
        }

        var opened = await Task.WhenAll(Store.OpenAsync(), Store.OpenAsync());
        await using var first = opened[0];
        await using var second = opened[1];
        Assert.Equal(InstanceFacts.CurrentFormat, (await first.DescribeAsync()).Format);
        var collection = await second.Collections.GetAsync("c");
        Assert.Equal("a", Assert.Single((await collection.SearchAsync("one")).Hits).Id);
        await collection.Documents.PutAsync("a.txt", "two"u8.ToArray());
        Assert.Equal("two", Assert.Single((await collection.Documents.SearchAsync("two")).Passages).Text);
    }

    private static DocumentDraft Draft(RecordCore core, string text, string name = "d")
    {
        var builder = new ExtractionBuilder();
        builder.Add(text);
        return core.Documents.Draft(name, false, new FileFacts("h", 1, 0, "test"), builder.Build(), null);
    }

    private static async Task<string?> PutAsync(RecordCore core, CollectionRow c, string text)
    {
        var written = await core.Documents.WriteAsync(c, Draft(core, text), default);
        return (await core.Documents.LoadAsync(c, [written.Id], default)).GetValueOrDefault(written.Id);
    }

    private static async Task<IEnumerable<string>> TextsAsync(RecordCore core, CollectionRow c) =>
        (await core.Documents.SearchAsync(c, new SearchRequest("글"), default)).Passages.Select(p => p.Text);

    /// <summary>A model that takes longer than a lease.</summary>
    private sealed class Slow : IEmbedder
    {
        private readonly DeterministicEmbedder _inner = new(16);

        public EmbeddingSpace Space => _inner.Space;

        public async Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct)
        {
            await Task.Delay(2000, ct);
            return await _inner.EmbedRecordsAsync(texts, ct);
        }

        public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => _inner.EmbedQueryAsync(query, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A model that refuses one phrase.</summary>
    private sealed class Picky : IEmbedder
    {
        private readonly DeterministicEmbedder _inner = new(16);

        public EmbeddingSpace Space => _inner.Space;

        public Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct) => texts.Any(t => t.Contains("거절할"))
            ? throw DocentException.NotAvailable(IndexLoader.EmbeddingRefused, "refused")
            : _inner.EmbedRecordsAsync(texts, ct);

        public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => _inner.EmbedQueryAsync(query, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task<RecordCore> CoreAsync(IEmbedder? model = null)
    {
        var embedder = model ?? new DeterministicEmbedder(16);
        var store = new SqlRecordStore(await DialectAsync());
        var facts = new InstanceFacts(InstanceFacts.CurrentFormat, InstanceFacts.Ready, embedder.Space, new InstanceLimits(1000, 100, 100, 100));
        await store.WriteFactsAsync(facts, default);
        return new RecordCore(store, _index, embedder, facts, timing: Quick);
    }

    private static async Task<CollectionRow> CollectionAsync(RecordCore core) => (await core.EnsureAsync("default", "c", null, [], default)).Row;

    /// <summary>An index that remembers texts and can be made to fail or stall.</summary>
    private sealed class FakeIndex : ISearchIndex
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, string> Texts { get; } = new();

        /// <summary>Every document part it ever got. It proposes them all, as an index that is behind may.</summary>
        public System.Collections.Concurrent.ConcurrentBag<string> Parts { get; } = [];

        public bool Fails { get; set; }

        public Func<Task>? OnceBeforeReplace { get; set; }

        public Func<Task>? OnceAfterReplace { get; set; }

        public Func<Task>? OnceBeforeDelete { get; set; }

        public int Replaced { get; private set; }

        public int Deleted { get; private set; }

        public Task ProvisionAsync(CancellationToken ct) => Task.CompletedTask;

        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task ReplaceAsync(IReadOnlyList<IndexEntry> entries, CancellationToken ct)
        {
            Check();
            Replaced++;
            if (OnceBeforeReplace is { } before)
            {
                OnceBeforeReplace = null;
                await before();
            }

            foreach (var part in entries.Where(e => e.Key.Kind == ItemKind.Document).SelectMany(e => e.Parts)) Parts.Add(part.Part.Id);
            foreach (var entry in entries) Texts[entry.Key.Id] = string.Join("\n", entry.Parts.Select(p => p.Part.Text));
            if (OnceAfterReplace is { } after)
            {
                OnceAfterReplace = null;
                await after();
            }
        }

        public async Task DeleteAsync(ItemKey key, CancellationToken ct)
        {
            Check();
            Deleted++;
            if (OnceBeforeDelete is { } before)
            {
                OnceBeforeDelete = null;
                await before();
            }

            Texts.TryRemove(key.Id, out _);
        }

        public Task PurgeAsync(string collectionUid, CancellationToken ct)
        {
            Check();
            Texts.Clear();
            return Task.CompletedTask;
        }

        public Task<Legs> SearchAsync(ItemKind kind, string collectionUid, string query, float[] vector, SearchConditions? conditions, IReadOnlyCollection<string>? onlyIds, int depth, CancellationToken ct) =>
            Task.FromResult(kind == ItemKind.Document ? new Legs([.. Parts.Distinct().Select(id => new Candidate(id, 1))], []) : new Legs([.. Texts.Keys.Select(id => new Candidate(id, 1))], []));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Check()
        {
            if (Fails) throw DocentException.NotAvailable("index_unavailable", "The index is down.");
        }
    }
}
