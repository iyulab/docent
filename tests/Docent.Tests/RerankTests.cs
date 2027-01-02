using System.Text;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteRerankTests : RerankTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresRerankTests(PostgresServer server) : RerankTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class RemoteSqliteRerankTests : RerankTests
{
    private protected override Store Store { get; } = new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresRerankTests(PostgresServer server) : RerankTests
{
    private protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));
}

/// <summary>A reranker puts the first results in order, and a search does not depend on it.</summary>
public abstract class RerankTests : IAsyncDisposable
{
    private readonly MockModelServer _models = MockModelServer.Start();

    private protected abstract Store Store { get; }

    private string Reranked => $"{Store.Deterministic};Rerank Endpoint={_models.Endpoint};Rerank Model={MockModelServer.RerankModel}";

    public async ValueTask DisposeAsync()
    {
        await _models.DisposeAsync();
        await Store.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task The_reranker_orders_the_first_results_and_the_others_follow()
    {
        var before = await FilledAsync();
        _models.Prefer = "번호 27";
        await using var docent = await Store.OpenAsync(Reranked + ";Rerank Depth=30");
        var c = await docent.Collections.GetAsync("c");

        var few = await c.Documents.SearchAsync("오븐 온도", top: 3);
        Assert.Equal(30, _models.LastReranked);
        var all = await c.Documents.SearchAsync("오븐 온도", top: 40);
        var records = await c.SearchAsync("오븐 온도", top: 40);

        Assert.StartsWith("오븐 온도 번호 27", all.Passages[0].Text);
        Assert.Equal(all.Passages.Take(3).Select(p => p.Text), few.Passages.Select(p => p.Text));
        Assert.Equal(all.Hits.Take(30).Select(h => h.RerankScore).OrderDescending(), all.Hits.Take(30).Select(h => h.RerankScore));
        Assert.All(all.Hits.Take(30), h => Assert.NotNull(h.RerankScore));
        Assert.Equal(before[30..], all.Passages.Skip(30).Select(p => p.Text));
        Assert.All(all.Hits.Skip(30), h => Assert.Null(h.RerankScore));
        Assert.Equal("27", records.Hits[0].Id);
        foreach (var (rerank, text) in new[] { (all.Explanation.Rerank, all.Explanation.ToString()), (records.Explanation.Rerank, records.Explanation.ToString()) })
        {
            Assert.Equal(new RerankReport(MockModelServer.RerankModel, 30, null), rerank);
            Assert.Contains("· first 30 reranked by 'mock-reranker' ·", text);
        }

        Assert.True(records.Explanation.Reranked);
    }

    [Fact]
    public async Task The_row_with_the_code_of_the_question_in_a_cell_stays_first()
    {
        await using var docent = await Store.OpenAsync(Reranked + ";Rerank Depth=3;Max Passage Length=60");
        var c = await docent.Collections.EnsureAsync("c");
        await c.Documents.PutAsync("rooms.xlsx", Workbook.Write(("소화기", [["관리번호", "자리", "비고"], .. Enumerable.Range(1, 40).Select(i => new[] { $"본관-{i}", $"{i}층 복도의 끝", "관리번호를 단 소화기는 벽에 걸어 두고 달마다 본다" })])));
        await c.Documents.PutAsync("memo.txt", Encoding.UTF8.GetBytes("관리번호가 본관-31인 소화기는 어디에 있나요 하고 묻는 사람이 있었다."));
        _models.Prefer = "본관-7";

        var hits = (await c.Documents.SearchAsync("관리번호가 본관-31인 소화기는 어디에 있나요", top: 5)).Passages;

        Assert.Contains("본관-31 |", hits[0].Text);
        Assert.Equal("소화기", hits[0].Sheet);
    }

    [Fact]
    public async Task The_reranker_sees_the_name_of_the_document_and_the_passage_stays_as_it_is()
    {
        await FilledAsync();
        _models.Prefer = "27.txt";
        await using var docent = await Store.OpenAsync(Reranked + ";Rerank Depth=30");
        var c = await docent.Collections.GetAsync("c");

        var first = (await c.Documents.SearchAsync("오븐 온도", top: 1)).Passages[0];

        Assert.Equal("27.txt", first.Document.Name);
        Assert.DoesNotContain("27.txt", first.Text);
    }

    [Fact]
    public async Task The_reranker_reads_the_search_text_of_a_record_too()
    {
        _models.Prefer = "단가";
        await using var docent = await Store.OpenAsync(Reranked);
        var c = await docent.Collections.EnsureAsync("c");
        await c.PutAsync([new DocentRecord("plain", "오븐 온도 3,500"), new DocentRecord("row", "A-102 3,500") { SearchText = "품목 단가" }]);

        Assert.Equal(["A-102 3,500", "오븐 온도 3,500"], (await c.SearchAsync("오븐 온도")).Hits.Select(h => h.Text));
    }

    [Fact]
    public async Task A_reranker_that_fails_leaves_the_order_and_says_so()
    {
        var before = await FilledAsync();
        await using var docent = await Store.OpenAsync(Reranked + ";Rerank Timeout=5");
        var c = await docent.Collections.GetAsync("c");

        _models.RerankTrouble = 500;
        await WithoutAsync("the server answered HTTP 500");
        _models.RerankTrouble = null;
        _models.RerankDelay = TimeSpan.FromMinutes(2);
        await WithoutAsync("the server did not answer within 5 s");

        // A slow one is not waited for again by the very next search.
        var asked = _models.Requests;
        await WithoutAsync("it did not answer in time a moment ago");
        Assert.Equal(asked, _models.Requests);

        async Task WithoutAsync(string why)
        {
            var found = await c.Documents.SearchAsync("오븐 온도", top: 40);
            Assert.Equal(before, found.Passages.Select(p => p.Text));
            Assert.All(found.Hits, h => Assert.Null(h.RerankScore));
            Assert.Contains(why, found.Explanation.Rerank!.Problem);
            Assert.Contains($"rerank by 'mock-reranker' did not run: {why}", found.Explanation.ToString());
        }
    }

    [Fact]
    public async Task One_that_cannot_tell_is_named_when_the_instance_is_opened_and_one_that_is_away_is_checked_later()
    {
        var before = await FilledAsync();
        _models.Muddled = true;
        var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync(Reranked));
        Assert.Equal(("rerank_cannot_tell", "Rerank Model"), (refusal.Rule, refusal.Subject));
        Assert.Contains("'mock-reranker'", refusal.Message);

        _models.RerankTrouble = 503;
        await using var docent = await Store.OpenAsync(Reranked);
        var c = await docent.Collections.GetAsync("c");
        Assert.Contains("HTTP 503", (await c.Documents.SearchAsync("오븐 온도")).Explanation.Rerank!.Problem);
        _models.RerankTrouble = null;
        var found = await c.Documents.SearchAsync("오븐 온도", top: 40);
        Assert.Contains("cannot tell", found.Explanation.Rerank!.Problem);
        Assert.Equal(before, found.Passages.Select(p => p.Text));
    }

    [Theory]
    [InlineData("Rerank Model=x", "missing_connection_item", "Rerank Endpoint")]
    [InlineData("Rerank Endpoint=http://127.0.0.1:1/v1", "missing_connection_item", "Rerank Model")]
    [InlineData("Rerank Endpoint=here;Rerank Model=x", "invalid_connection_item", "Rerank Endpoint")]
    [InlineData("Rerank Endpoint=http://127.0.0.1:1/v1;Rerank Model=x;Rerank Depth=0", "invalid_connection_item", "Rerank Depth")]
    [InlineData("Rerank Endpoint=http://127.0.0.1:1/v1;Rerank Model=x;Rerank Timeout=soon", "invalid_connection_item", "Rerank Timeout")]
    [InlineData("Rerank=server", "invalid_connection_item", "Rerank")]
    [InlineData("Rerank=local", "missing_connection_item", "Rerank Model")]
    [InlineData("Rerank=local;Rerank Model=x;Rerank Endpoint=http://127.0.0.1:1/v1", "invalid_connection_item", "Rerank Endpoint")]
    [InlineData("Rerank=local;Rerank Model=x;Rerank Key=k", "invalid_connection_item", "Rerank Key")]
    [InlineData("Rerank=local;Rerank Model=/nowhere", "rerank_model_not_found", "Rerank Model")]
    public async Task What_is_wrong_in_the_connection_string_is_named(string items, string rule, string subject)
    {
        var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync($"{Store.Deterministic};{items}"));
        Assert.Equal((rule, subject), (refusal.Rule, refusal.Subject));
    }

    [Fact]
    public async Task A_model_without_its_tokenizer_is_refused_by_the_name_of_the_file()
    {
        var folder = Directory.CreateTempSubdirectory("docent-rerank-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "model.onnx"), "x");
            var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync($"{Store.Deterministic};Rerank=local;Rerank Model={folder}"));
            Assert.Equal(("rerank_model_incomplete", "Rerank Model"), (refusal.Rule, refusal.Subject));
            Assert.StartsWith("tokenizer.json is not beside the model", refusal.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Forty documents and as many records, and the order in which they are found without a reranker.</summary>
    private async Task<string[]> FilledAsync()
    {
        await using var docent = await Store.OpenAsync();
        var c = await docent.Collections.EnsureAsync("c");
        for (var i = 0; i < 40; i++) await c.Documents.PutAsync($"{i:00}.txt", Encoding.UTF8.GetBytes(TextOf(i)));
        await c.PutAsync([.. Enumerable.Range(0, 40).Select(i => new DocentRecord($"{i:00}", TextOf(i)))]);
        var found = await c.Documents.SearchAsync("오븐 온도", top: 40);
        Assert.Null(found.Explanation.Rerank);
        Assert.Contains("· no rerank ·", found.Explanation.ToString());
        return [.. found.Passages.Select(p => p.Text)];

        static string TextOf(int i) => $"오븐 온도 번호 {i:00}" + new string('가', i);
    }
}
