using System.Text.Json;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteRecordContract : RecordContract
{
    protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresRecordContract(PostgresServer server) : RecordContract
{
    protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class RemoteSqliteRecordContract : RecordContract
{
    protected override Store Store { get; } = new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresRecordContract(PostgresServer server) : RecordContract
{
    protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));
}

/// <summary>What docent promises, through its public API only. Every store runs the same tests, inside the process and behind a server.</summary>
public abstract class RecordContract : IAsyncLifetime
{
    protected abstract Store Store { get; }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => Store.DisposeAsync();

    [Theory]
    [InlineData("""{"kind":"time","start":723,"end":2461}""")]
    [InlineData("""{"end":2461.50,"kind":"time","start":7.23e2}""")]
    [InlineData("""{ "kind" : "page", "page" : 7, "note" : "원문" }""")]
    public async Task Anchors_come_back_exactly_as_sent(string anchor)
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(new DocentRecord("a", "budget review") { Anchor = Anchor.Parse(anchor) });

        Assert.Equal(anchor, (await notes.GetAsync("a"))!.Anchor!.Json);
        Assert.Equal(anchor, Assert.Single((await notes.SearchAsync("budget")).Hits).Anchor!.Json);
    }

    [Theory]
    [InlineData("  spaces and a trailing newline \n")]
    [InlineData("CRLF\r\nand\ttab, 'quotes' \"too\" and a backslash \\")]
    [InlineData("한국어와 日本語, emoji 👩‍👩‍👧 and combining e\u0301")]
    public async Task Texts_and_attributes_come_back_exactly_as_sent(string text)
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(new DocentRecord("a", text) { Attributes = { ["who"] = text } });

        var stored = await notes.GetAsync("a");

        Assert.Equal(text, stored!.Text);
        Assert.Equal(text, stored.Attributes["who"]);
        Assert.Equal("a", Assert.Single((await notes.SearchAsync("anything", where: Where("who", text))).Hits).Id);
    }

    [Fact]
    public async Task Attribute_values_keep_their_types()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(new DocentRecord("a", "text")
        {
            Attributes = { ["who"] = "kim", ["when"] = "2026-04-12T09:00:00+09:00", ["size"] = 1.50, ["open"] = true, ["tags"] = new[] { "x", "y", "x" } },
        });

        var attributes = (await notes.GetAsync("a"))!.Attributes;

        Assert.Equal("kim", attributes["who"]);
        Assert.Equal(new DateTimeOffset(2026, 4, 12, 0, 0, 0, TimeSpan.Zero), attributes["when"]);
        Assert.Equal(1.5m, attributes["size"]);
        Assert.Equal(true, attributes["open"]);
        Assert.Equal(new[] { "x", "y" }, attributes["tags"]);
    }

    [Fact]
    public async Task A_record_is_found_by_its_search_text_and_returns_its_own_text_only()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        const string words = " 품목 | 단가 | 공급처 \r\nwarehouse price list";
        await notes.PutAsync([new DocentRecord("row", "A-102 | 3,500 | 대한상사") { SearchText = words }, new DocentRecord("other", "점심은 구내식당에서 먹기로 했다.")]);

        var hit = (await notes.SearchAsync("warehouse")).Hits[0];
        Assert.Equal(("row", "A-102 | 3,500 | 대한상사", words), (hit.Id, hit.Text, hit.Record.SearchText));
        Assert.DoesNotContain("warehouse", hit.ToString());
        Assert.Equal(words, (await notes.GetAsync("row"))!.SearchText);
        Assert.Null((await notes.GetAsync("other"))!.SearchText);
        Assert.True((await notes.SearchAsync("warehouse")).Explanation.KeywordCandidates == 1);

        // It is content like any other: what changes it is a new version, and what drops it takes it out of the index.
        var record = new DocentRecord("row", "A-102 | 3,500 | 대한상사") { SearchText = words };
        Assert.Equal((1, PutOutcome.Unchanged), Result(await notes.PutAsync(record)));
        Assert.Equal((2, PutOutcome.Replaced), Result(await notes.PutAsync(record with { SearchText = "invoice" })));
        Assert.Equal((0, 1), (await Keywords("warehouse"), await Keywords("invoice")));
        Assert.Equal((3, PutOutcome.Replaced), Result(await notes.PutAsync(record with { SearchText = null })));
        Assert.Equal((0, 1), (await Keywords("invoice"), await Keywords("대한상사")));

        static (long, PutOutcome) Result(PutResult put) => (put.Version, put.Outcome);
        async Task<int> Keywords(string query) => (await notes.SearchAsync(query)).Explanation.KeywordCandidates;
    }

    [Fact]
    public async Task Changed_content_raises_the_version_and_identical_content_does_not()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        var record = new DocentRecord("a", "first text") { Attributes = { ["who"] = "kim", ["size"] = 1 }, Anchor = Anchor.Page(1) };

        var results = new List<(long, PutOutcome)>();
        foreach (var put in new[]
                 {
                     record,
                     record,
                     new DocentRecord("a", "first text") { Attributes = { ["size"] = 1.0, ["who"] = "kim" }, Anchor = Anchor.Page(1) },
                     record with { Text = "second text" },
                     record with { Text = "second text", Anchor = Anchor.Page(2) },
                     record with { Text = "second text", Anchor = Anchor.Page(2), Attributes = new Dictionary<string, object> { ["who"] = "lee" } },
                 })
        {
            var result = await notes.PutAsync(put);
            Assert.Equal(IndexState.Current, result.Index);
            results.Add((result.Version, result.Outcome));
        }

        Assert.Equal([(1, PutOutcome.Created), (1, PutOutcome.Unchanged), (1, PutOutcome.Unchanged), (2, PutOutcome.Replaced), (3, PutOutcome.Replaced), (4, PutOutcome.Replaced)], results);
        Assert.Empty((await notes.SearchAsync("text", where: Where("who", "kim"))).Hits);
        Assert.Equal(4, Assert.Single((await notes.SearchAsync("text", where: Where("who", "lee"))).Hits).Version);
    }

    [Fact]
    public async Task Conditions_combine_with_and_over_attributes_and_over_values()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(
        [
            new DocentRecord("a", "alpha") { Attributes = { ["who"] = "kim", ["tags"] = new[] { "x", "y" }, ["size"] = 1, ["open"] = true } },
            new DocentRecord("b", "beta") { Attributes = { ["who"] = "kim", ["tags"] = new[] { "x" }, ["size"] = 2, ["open"] = false } },
            new DocentRecord("c", "gamma") { Attributes = { ["who"] = "lee", ["tags"] = new[] { "y" } } },
            new DocentRecord("d", "delta"),
        ]);

        async Task<string> Ids(Dictionary<string, object> where) => string.Concat((await notes.SearchAsync("alpha", where: where)).Hits.Select(h => h.Id).Order());

        Assert.Equal("ab", await Ids(Where("who", "kim")));
        Assert.Equal("ac", await Ids(Where("tags", "y")));
        Assert.Equal("a", await Ids(Where("tags", new[] { "y", "x" })));
        Assert.Equal("b", await Ids(Where("size", 2.0m)));
        Assert.Equal("b", await Ids(Where("open", false)));
        Assert.Equal("b", await Ids(new() { ["who"] = "kim", ["size"] = 2 }));
        Assert.Equal("", await Ids(new() { ["who"] = "lee", ["size"] = 2 }));
        Assert.Equal("abcd", await Ids([]));

        // An attribute that holds one value cannot be two things at once, so several values are alternatives.
        Assert.Equal("abc", await Ids(Where("who", new[] { "kim", "lee" })));
        Assert.Equal("c", await Ids(Where("who", new[] { "lee", "nobody", "lee" })));
        Assert.Equal("ab", await Ids(Where("size", new[] { 1, 2, 3 })));
        Assert.Equal("ac", await Ids(new() { ["who"] = new[] { "kim", "lee" }, ["tags"] = new[] { "y" } }));
        Assert.Equal("b", await Ids(new() { ["who"] = new[] { "kim", "lee" }, ["size"] = new[] { 2, 3 }, ["tags"] = "x" }));
        Assert.Equal("", await Ids(Where("who", new[] { "nobody", "none" })));
    }

    [Fact]
    public async Task Alternatives_find_what_a_search_without_them_finds_with_the_same_scores()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        string[] people = ["kim", "lee", "park"];
        await notes.PutAsync(Enumerable.Range(0, 300).Select(i => new DocentRecord($"n{i}", $"budget {(i % 7 == 0 ? "review " : "")}{(i % 11 == 0 ? "quarter " : "")}note {i}") { Attributes = { ["who"] = people[i * i % 3] } }));

        async Task<string[]> Found(Dictionary<string, object> where) =>
            [.. (await notes.SearchAsync("budget review quarter", 40, where)).Hits.OrderByDescending(h => Math.Round(h.Score, 5)).ThenBy(h => h.Id, StringComparer.Ordinal).Select(h => $"{h.Id} {h.Score:F5}")];

        Assert.Equal((await Found([])).Take(30), (await Found(Where("who", people))).Take(30));
    }

    [Fact]
    public async Task Conditions_reach_a_record_behind_hundreds_of_nearer_ones()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(Enumerable.Range(0, 400).Select(i => new DocentRecord($"n{i}", $"budget review {i}") { Attributes = { ["who"] = "kim" } }));
        await notes.PutAsync(new DocentRecord("far", "unrelated words") { Attributes = { ["who"] = "lee" } });

        var found = await notes.SearchAsync("budget review", top: 1, where: Where("who", "lee"));
        Assert.Equal("far", Assert.Single(found.Hits).Id);
        Assert.Equal($"{found.Hits[0]}\n{found.Explanation}", found.ToString());
        Assert.Equal(100, (await notes.SearchAsync("budget review", top: 100)).Hits.Count);
    }

    [Fact]
    public async Task In_a_small_collection_a_record_with_a_word_of_the_query_comes_before_one_with_none()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(
        [
            new DocentRecord("both", "3분기 예산 검토는 다음 주로 미루고 먼저 인건비 항목을 확인한다."),
            new DocentRecord("one", "예산 초안을 정리한 결과를 공유했다."),
            new DocentRecord("none", "점심은 구내식당에서 먹기로 했다."),
        ]);

        var hits = (await notes.SearchAsync("예산 검토", top: 3)).Hits;

        Assert.Equal(["both", "one", "none"], hits.Select(h => h.Id));
        Assert.True(hits[1].Score > hits[2].Score);
    }

    [Fact]
    public async Task Asking_for_more_results_does_not_reorder_the_first_ones()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        // Sixty records near the query in letters that hold none of its words, eighty that hold its words among many
        // others: each leg finds its own kind first, and the other kind only further down.
        await notes.PutAsync(Enumerable.Range(0, 60).Select(i => new DocentRecord($"near{i:D2}", $"budgetreview{(char)('a' + i % 26)}{(char)('a' + i / 26)}")));
        await notes.PutAsync(Enumerable.Range(0, 80).Select(i => new DocentRecord($"word{i:D2}",
            $"budget {string.Join(' ', Enumerable.Range(0, 30).Select(k => $"filler{i}x{k}"))} review")));

        var few = await notes.SearchAsync("budget review", top: 5);
        var many = await notes.SearchAsync("budget review", top: 60);

        Assert.Equal(few.Hits.Select(h => h.Id), many.Hits.Take(5).Select(h => h.Id));
        Assert.Equal(few.Hits.Select(h => h.Score), many.Hits.Take(5).Select(h => h.Score));
    }

    [Fact]
    public async Task A_batch_with_one_bad_record_stores_nothing()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        var good = new DocentRecord("good", "text");
        foreach (var (bad, rule) in new (DocentRecord, string)[]
                 {
                     (new("b", "text") { Attributes = { ["room"] = "3F" } }, "unknown_attribute"),
                     (new("b", "text") { Attributes = { ["when"] = "2026-04-12T09:00:00" } }, "date_without_offset"),
                     (new("b", "text") { Attributes = { ["when"] = new DateTime(2026, 4, 12) } }, "date_without_offset"),
                     (new("b", "text") { Attributes = { ["size"] = "large" } }, "attribute_type_mismatch"),
                     (new("b", "text") { Attributes = { ["who"] = new[] { "kim", "lee" } } }, "attribute_not_multi"),
                     (new("b", "text") { Attributes = { ["tags"] = Array.Empty<string>() } }, "empty_attribute"),
                     (new("b", " "), "empty_text"),
                     (new("b", "broken \ud83d pair"), "invalid_text"),
                     (new("b", new string('x', DocentLimits.DefaultMaxTextLength + 1)), "text_too_long"),
                     (new("b", "text") { SearchText = " " }, "empty_search_text"),
                     (new("b", "text") { SearchText = "broken \ud83d pair" }, "invalid_search_text"),
                     (new("b", "text") { SearchText = new string('x', DocentLimits.DefaultMaxTextLength + 1) }, "search_text_too_long"),
                     (new("../b", "text"), "invalid_record_id"),
                     (new("good", "other text"), "duplicate_id"),
                 })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(() => notes.PutAsync([good, bad]));
            Assert.Equal((rule, DocentErrorKind.InvalidInput, 1), (refusal.Rule, refusal.Kind, refusal.Index!.Value));
        }

        Assert.Null(await notes.GetAsync("good"));
        Assert.Equal(EmptyReason.EmptyCollection, (await notes.SearchAsync("text")).Explanation.EmptyReason);
    }

    [Fact]
    public async Task One_of_several_values_of_a_multi_attribute_can_be_enough()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(
        [
            new("both", "budget review") { Attributes = { ["tags"] = new[] { "x", "y" }, ["who"] = "kim" } },
            new("x", "budget review of march") { Attributes = { ["tags"] = "x", ["who"] = "lee" } },
            new("y", "budget review of april") { Attributes = { ["tags"] = new[] { "y", "z" }, ["who"] = "kim" } },
            new("z", "budget review of may") { Attributes = { ["tags"] = "z", ["who"] = "kim" } },
            new("none", "budget review of june"),
        ]);
        var tags = Where("tags", new[] { "x", "y" });

        var any = await notes.SearchAsync(new SearchRequest("budget review") { WhereAny = tags });
        Assert.Equal(["both", "x", "y"], any.Hits.Select(h => h.Id).Order(StringComparer.Ordinal));
        Assert.Equal(3, any.Explanation.VectorCandidates);
        Assert.Equal(["both"], (await notes.SearchAsync(new SearchRequest("budget review") { Where = tags })).Hits.Select(h => h.Id));
        Assert.Equal(["both", "y"], (await notes.SearchAsync(new SearchRequest("budget review") { Where = Where("who", "kim"), WhereAny = tags })).Hits.Select(h => h.Id).Order(StringComparer.Ordinal));
        Assert.Equal(["y"], (await notes.SearchAsync(new SearchRequest("budget review") { Where = Where("tags", "z"), WhereAny = tags })).Hits.Select(h => h.Id));
    }

    [Fact]
    public async Task Records_that_fit_equally_well_come_in_the_order_of_their_ids()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        foreach (var id in new[] { "d", "b", "e", "a", "c" }) await notes.PutAsync(new DocentRecord(id, "the budget review is on Thursday"));

        Assert.Equal(["a", "b", "c", "d", "e"], (await notes.SearchAsync("budget review")).Hits.Select(h => h.Id));
    }

    [Fact]
    public async Task A_code_inside_a_question_finds_the_record_that_holds_it()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync(Enumerable.Range(0, 60).Select(i => new DocentRecord($"other-{i:00}", $"경고등이 뜨면 어떻게 하나요 {i}번 안내")));
        await notes.PutAsync(new DocentRecord("code", "냉각수 온도 이상은 E-4102 로 나타나며 전원을 끄고 담당자를 부른다"));

        Assert.Equal("code", (await notes.SearchAsync("E-4102가 뜨면 어떻게 하나요")).Hits[0].Id);
    }

    [Fact]
    public async Task A_search_among_named_records_is_not_crowded_out_by_the_others()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);

        // More records that match better than a search looks at in its first round, and those asked for match worst.
        await notes.PutAsync(Enumerable.Range(0, 480).Select(i => new DocentRecord($"near-{i}", $"budget review {i}")));
        await notes.PutAsync(Enumerable.Range(0, 480).Select(i => new DocentRecord($"far-{i}", $"lunch was served in hall {i}") { Attributes = { ["tags"] = i % 2 == 0 ? "x" : "y" } }));
        var far = Enumerable.Range(0, 480).Select(i => $"far-{i}").Append("gone").ToArray();

        var found = await notes.SearchAsync(new SearchRequest("budget review") { Among = far, Top = 100 });
        Assert.Equal(100, found.Hits.Count);
        Assert.All(found.Hits, h => Assert.StartsWith("far-", h.Id));
        Assert.Equal(["far-4"], (await notes.SearchAsync(new SearchRequest("hall") { Among = ["far-4", "far-5"], WhereAny = Where("tags", new[] { "x", "z" }) })).Hits.Select(h => h.Id));
        Assert.Equal(EmptyReason.NothingMeetsConditions, (await notes.SearchAsync(new SearchRequest("hall") { Among = ["gone"] })).Explanation.EmptyReason);
    }

    [Fact]
    public async Task Searches_are_refused_by_rule_rather_than_bent()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);

        async Task<string> Rule(SearchRequest request) => (await Assert.ThrowsAsync<DocentException>(() => notes.SearchAsync(request))).Rule;

        Assert.Equal("empty_query", await Rule(new(" ")));
        Assert.Equal("invalid_top", await Rule(new("q") { Top = 0 }));
        Assert.Equal("invalid_top", await Rule(new("q") { Top = DocentLimits.DefaultMaxResults + 1 }));
        Assert.Equal("query_too_long", await Rule(new(new string('q', DocentLimits.DefaultMaxQueryLength + 1))));
        Assert.Equal("unknown_attribute", await Rule(new("q") { Where = Where("room", 1) }));
        Assert.Equal("date_without_offset", await Rule(new("q") { Where = Where("when", "2026-04-12") }));
        Assert.Equal("empty_attribute", await Rule(new("q") { Where = Where("who", Array.Empty<string>()) }));
        Assert.Equal("too_many_alternatives", await Rule(new("q") { Where = Where("size", Enumerable.Range(0, DocentLimits.MaxConditionCombinations + 1).ToArray()) }));
        Assert.Equal("too_many_alternatives", await Rule(new("q") { WhereAny = Where("tags", Enumerable.Range(0, DocentLimits.MaxConditionCombinations + 1).Select(i => $"t{i}").ToArray()) }));
        Assert.Equal("unknown_attribute", await Rule(new("q") { WhereAny = Where("room", 1) }));
        Assert.Equal("empty_among", await Rule(new("q") { Among = [] }));
        Assert.Equal("too_many_among", await Rule(new("q") { Among = [.. Enumerable.Range(0, DocentLimits.MaxAmong + 1).Select(i => $"r{i}")] }));
    }

    [Fact]
    public async Task Namespaces_do_not_see_each_other()
    {
        await using var first = await Store.OpenAsync(ns: "t1");
        await using var second = await Store.OpenAsync(ns: "t2");
        var one = await Notes(first.Namespace("t1"));
        var two = await Notes(second.Namespace("t2"));
        await one.PutAsync(new DocentRecord("a", "budget of one"));
        await two.PutAsync(new DocentRecord("a", "budget of two"));

        Assert.Equal("budget of one", Assert.Single((await one.SearchAsync("budget")).Hits).Text);
        Assert.Equal("budget of two", Assert.Single((await two.SearchAsync("budget")).Hits).Text);
        await first.Namespace("t1").DeleteAsync("notes", "notes");
        Assert.Empty(await first.Namespace("t1").ListAsync());
        Assert.Equal("budget of two", Assert.Single((await two.SearchAsync("budget")).Hits).Text);
    }

    [Fact]
    public async Task A_deleted_collection_does_not_come_back()
    {
        await using var docent = await Store.OpenAsync();
        var old = await Notes(docent);
        await old.PutAsync(new DocentRecord("a", "budget"));

        foreach (var confirm in new[] { null, "", "Notes" })
            Assert.Equal("confirmation_required", (await Assert.ThrowsAsync<DocentException>(() => docent.Collections.DeleteAsync("notes", confirm))).Rule);
        await docent.Collections.DeleteAsync("notes", "notes");
        var fresh = await Notes(docent);

        Assert.True(fresh.WasCreated);
        Assert.Empty((await fresh.SearchAsync("budget")).Hits);
        Assert.Null(await fresh.GetAsync("a"));
        foreach (var use in new Func<Task>[] { () => old.PutAsync(new DocentRecord("b", "x")), () => old.SearchAsync("budget"), () => old.GetAsync("a"), () => old.DeleteAsync("a"), () => old.SyncStatusAsync() })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(use);
            Assert.Equal((DocentErrorKind.NotFound, "collection_not_found"), (refusal.Kind, refusal.Rule));
        }

        Assert.DoesNotContain("budget", await Store.DumpAsync().ContinueWith(d => Store is PostgresStore ? d.Result : ""));
        Assert.True((await docent.SyncStatusAsync()).IsInSync);
    }

    [Fact]
    public async Task A_deleted_record_is_gone_and_its_ID_can_be_used_again()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        await notes.PutAsync([new DocentRecord("a", "budget one"), new DocentRecord("b", "budget two")]);

        Assert.True(await notes.DeleteAsync("a"));
        Assert.False(await notes.DeleteAsync("a"));

        Assert.Null(await notes.GetAsync("a"));
        Assert.Equal("b", Assert.Single((await notes.SearchAsync("budget")).Hits).Id);
        var again = await notes.PutAsync(new DocentRecord("a", "lunch menu"));
        Assert.Equal((1, PutOutcome.Created, IndexState.Current), (again.Version, again.Outcome, again.Index));
        Assert.Equal("lunch menu", (await notes.SearchAsync("lunch", top: 1)).Hits[0].Text);
    }

    [Fact]
    public async Task Declaring_again_is_harmless_and_declaring_differently_is_a_conflict()
    {
        await using var docent = await Store.OpenAsync();
        var first = await docent.Collections.EnsureAsync("c", c => c.Description("one").Attribute("x", AttributeType.String).Attribute("y", AttributeType.Bool));
        var second = await docent.Collections.EnsureAsync("c", c => c.Description("two").Attribute("y", AttributeType.Bool).Attribute("x", AttributeType.String));

        Assert.True(first.WasCreated);
        Assert.False(second.WasCreated);
        Assert.Equal("two", Assert.Single(await docent.Collections.ListAsync()).Description);
        var refusal = await Assert.ThrowsAsync<DocentException>(() => docent.Collections.EnsureAsync("c", c => c.Description("three").Attribute("x", AttributeType.String, multi: true)));
        Assert.Equal((DocentErrorKind.Conflict, "collection_declared_differently"), (refusal.Kind, refusal.Rule));
        Assert.Equal("two", Assert.Single(await docent.Collections.ListAsync()).Description);
    }

    [Fact]
    public async Task Another_client_sees_collections_space_and_records_from_the_connection_string_alone()
    {
        await using var writer = await Store.OpenAsync();
        var notes = await Notes(writer);
        await notes.PutAsync(new DocentRecord("a", "budget one"));
        await using var reader = await Store.OpenAsync();
        var seen = await reader.Collections.GetAsync("notes");
        Assert.Equal("budget one", Assert.Single((await seen.SearchAsync("budget")).Hits).Text);

        await notes.PutAsync(new DocentRecord("a", "budget two"));

        var hit = Assert.Single((await seen.SearchAsync("budget")).Hits);
        Assert.Equal(("budget two", 2, false), (hit.Text, hit.Version, hit.IsLagging));
        Assert.Equal(notes.Attributes, seen.Attributes);
        Assert.Equal(writer.EmbeddingSpace, reader.EmbeddingSpace);
        Assert.Contains("notes · 1 record · 0 lagging", (await reader.DescribeAsync()).ToString());
    }

    [Fact]
    public async Task Writers_of_the_same_record_converge()
    {
        await using var one = await Store.OpenAsync();
        await using var two = await Store.OpenAsync();
        await Notes(one);
        var handles = new[] { await one.Collections.GetAsync("notes"), await two.Collections.GetAsync("notes") };

        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++) await handles[w % 2].PutAsync([new DocentRecord("a", $"writer {w} text {i}"), new DocentRecord($"own-{w}", $"own {i}")]);
        })));

        var stored = (await handles[0].GetAsync("a"))!;
        Assert.Equal((80, IndexState.Current), (stored.Version, stored.Index));
        Assert.True((await one.SyncStatusAsync()).IsInSync);

        // The index must hold the last text, not merely claim to: its own words find it first.
        var hit = (await handles[1].SearchAsync(stored.Text, top: 1)).Hits[0];
        Assert.Equal(stored.Text, hit.Text);
    }

    [Fact]
    public async Task Records_put_and_deleted_at_the_same_time_leave_nothing_half_done()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
                if (w % 2 == 0) await notes.PutAsync(new DocentRecord("a", $"budget {w} {i}"));
                else await notes.DeleteAsync("a");
        })));
        await notes.PutAsync(new DocentRecord("a", "final words"));

        Assert.True((await docent.SyncStatusAsync()).IsInSync);
        Assert.Equal("final words", Assert.Single((await notes.SearchAsync("final words")).Hits).Text);
    }

    [Fact]
    public async Task Clients_that_create_the_same_instance_at_once_get_one_instance()
    {
        var clients = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => Store.OpenAsync())));

        var created = await Task.WhenAll(clients.Select(c => Notes(c)));

        Assert.Single(created, c => c.WasCreated);
        foreach (var client in clients) await client.DisposeAsync();
    }

    [Fact]
    public async Task A_refused_text_is_stored_and_catches_up_without_a_new_version()
    {
        await using var server = MockModelServer.Start();
        await using var docent = await Store.OpenAsync(Remote(server));
        var notes = await Notes(docent);
        await notes.PutAsync([new DocentRecord("old", "budget review") { Attributes = { ["who"] = "kim" } }, new DocentRecord("other", "lunch")]);
        server.Refuse = "poison";
        var edited = new DocentRecord("old", "budget poison") { Attributes = { ["who"] = "lee" } };
        var fresh = new DocentRecord("new", "fresh poison");

        var behind = await notes.PutAsync([edited, fresh, new DocentRecord("fine", "fine text")]);

        Assert.Equal([(2, IndexState.Lagging), (1, IndexState.NotIndexed), (1, IndexState.Current)], behind.Select(p => (p.Version, p.Index)));
        Assert.Equal(2, (await notes.SyncStatusAsync()).LaggingRecords);
        var hit = (await notes.SearchAsync("budget", top: 1)).Hits[0];
        Assert.Equal(("old", "budget poison", true), (hit.Id, hit.Text, hit.IsLagging));

        // Conditions are judged on what is stored, even before the index knows about it.
        Assert.Equal("old", Assert.Single((await notes.SearchAsync("budget", where: Where("who", "lee"))).Hits).Id);
        Assert.Empty((await notes.SearchAsync("budget", where: Where("who", "kim"))).Hits);

        server.Refuse = null;
        var caughtUp = await notes.PutAsync([edited, fresh]);
        Assert.Equal([(2, PutOutcome.Unchanged, IndexState.Current), (1, PutOutcome.Unchanged, IndexState.Current)], caughtUp.Select(p => (p.Version, p.Outcome, p.Index)));
        Assert.True((await notes.SyncStatusAsync()).IsInSync);
        Assert.Equal("new", (await notes.SearchAsync("fresh poison", top: 1)).Hits[0].Id);
    }

    [Fact]
    public async Task Reconciling_finishes_what_was_left_behind()
    {
        await using var server = MockModelServer.Start(refuse: "poison");
        await using var docent = await Store.OpenAsync(Remote(server));
        var notes = await Notes(docent);
        await notes.PutAsync([new DocentRecord("a", "poison one"), new DocentRecord("b", "poison two")]);

        var stuck = await docent.ReconcileAsync();
        server.Refuse = null;
        var done = await docent.ReconcileAsync();

        Assert.Equal(2, stuck.Status.LaggingRecords);
        Assert.Contains("refused", stuck.Problem);
        Assert.True(done.Status.IsInSync);
        Assert.Null(done.Problem);
        Assert.Equal(2, (await notes.SearchAsync("poison")).Hits.Count);
    }

    [Fact]
    public async Task With_the_embedding_server_down_records_are_kept_and_searches_are_unavailable()
    {
        const string key = "sk-test-0123456789-secret";
        var server = MockModelServer.Start();
        await using var docent = await Store.OpenAsync($"{Remote(server)};Embedding Key={key}");
        var notes = await Notes(docent);
        await notes.PutAsync(new DocentRecord("a", "budget"));
        Assert.Equal($"Bearer {key}", server.LastAuthorization);
        await server.DisposeAsync();

        var put = await notes.PutAsync(Enumerable.Range(0, 100).Select(i => new DocentRecord($"d{i}", $"budget {i}")));
        var refusal = await Assert.ThrowsAsync<DocentException>(() => notes.SearchAsync("budget"));

        Assert.All(put, p => Assert.Equal((IndexState.NotIndexed, true), (p.Index, p.IsRetryable)));
        Assert.Equal((DocentErrorKind.Unavailable, "embedding_unavailable", true), (refusal.Kind, refusal.Rule, refusal.IsRetryable));
        Assert.Equal("budget 7", (await notes.GetAsync("d7"))!.Text);
        foreach (var text in new[] { refusal.ToString(), put[0].ToString(), (await docent.DescribeAsync()).ToString(), await Store.DumpAsync() }) Assert.DoesNotContain(key, text);
    }

    [Fact]
    public async Task A_server_in_trouble_is_an_outage_not_a_refusal_of_each_text()
    {
        await using var server = MockModelServer.Start();
        await using var docent = await Store.OpenAsync(Remote(server));
        var notes = await Notes(docent);
        server.Trouble = 503;

        var put = await notes.PutAsync(Enumerable.Range(0, 100).Select(i => new DocentRecord($"d{i}", $"budget {i}")));

        Assert.All(put, p => Assert.Contains("HTTP 503", p.Problem));
        Assert.InRange(server.Requests, 1, 10);
        Assert.Equal("embedding_unavailable", (await Assert.ThrowsAsync<DocentException>(() => notes.SearchAsync("budget"))).Rule);
    }

    [Fact]
    public async Task An_instance_refuses_another_embedding_space()
    {
        await using (var docent = await Store.OpenAsync()) await Notes(docent);

        foreach (var other in new[] { "Embedding=deterministic;Dimensions=128", "Embedding=openai;Embedding Endpoint=http://localhost:1/v1;Model=other;Dimensions=256" })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync(other));
            Assert.Equal((DocentErrorKind.Conflict, "embedding_space_mismatch"), (refusal.Kind, refusal.Rule));
            Assert.Contains("deterministic char-ngrams · 256 dims", refusal.Message);
        }

        Assert.Equal("missing_connection_item", (await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync(""))).Rule);
    }

    [Fact]
    public async Task Prefixes_reach_the_server_and_the_one_of_passages_belongs_to_the_instance()
    {
        await using var server = MockModelServer.Start();
        await using (var docent = await Store.OpenAsync($"{Remote(server)};Query Prefix=\"Instruct: find\nQuery: \";Passage Prefix='passage: '"))
        {
            var notes = await Notes(docent);
            await notes.PutAsync(new DocentRecord("a", "budget"));
            Assert.Equal(["passage: budget"], server.LastTexts);

            var found = Assert.Single((await notes.SearchAsync("budget")).Hits);

            Assert.Equal(["Instruct: find\nQuery: budget"], server.LastTexts);
            Assert.Equal("budget", found.Text);
        }

        await (await Store.OpenAsync($"{Remote(server)};Query Prefix=other;Passage Prefix='passage: '")).DisposeAsync();
        foreach (var other in new[] { "", ";Passage Prefix=passage:" })
            Assert.Equal("embedding_space_mismatch", (await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync(Remote(server) + other))).Rule);
    }

    [Fact]
    public async Task Limits_are_set_at_creation_and_kept_by_the_instance()
    {
        await using (var docent = await Store.OpenAsync("Embedding=deterministic;Max Text Length=10;Max Batch Size=2")) await Notes(docent);

        await using var again = await Store.OpenAsync();
        var notes = await again.Collections.GetAsync("notes");
        Assert.Equal("text_too_long", (await Assert.ThrowsAsync<DocentException>(() => notes.PutAsync(new DocentRecord("a", "eleven char")))).Rule);
        Assert.Equal("batch_too_large", (await Assert.ThrowsAsync<DocentException>(() => notes.PutAsync([new("a", "a"), new("b", "b"), new("c", "c")]))).Rule);
        Assert.Equal("instance_limit_mismatch", (await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync("Embedding=deterministic;Max Text Length=20"))).Rule);
    }

    [Fact]
    public async Task Attributes_may_come_as_JSON()
    {
        await using var docent = await Store.OpenAsync();
        var notes = await Notes(docent);
        var attributes = JsonSerializer.Deserialize<Dictionary<string, object>>("""{"who":"kim","size":3,"open":true,"tags":["x"],"when":"2026-04-12T00:00:00Z"}""")!;

        await notes.PutAsync(new DocentRecord("a", "text") { Attributes = attributes });

        Assert.Equal("a", Assert.Single((await notes.SearchAsync("text", where: attributes)).Hits).Id);
    }

    private static Task<DocentCollection> Notes(DocentClient docent) => Notes(docent.Collections);

    private static Task<DocentCollection> Notes(DocentCollections collections) => collections.EnsureAsync("notes", c => c
        .Attribute("who", AttributeType.String)
        .Attribute("when", AttributeType.Date)
        .Attribute("size", AttributeType.Number)
        .Attribute("open", AttributeType.Bool)
        .Attribute("tags", AttributeType.String, multi: true));

    private static Dictionary<string, object> Where(string name, object value) => new() { [name] = value };

    private static string Remote(MockModelServer server) =>
        $"Embedding=openai;Embedding Endpoint={server.Endpoint};Model={MockModelServer.Model};Dimensions={MockModelServer.Dimensions}";
}
