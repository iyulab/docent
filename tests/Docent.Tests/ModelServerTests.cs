using Docent.Quickstart;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Docent.Tests;

/// <summary>Texts, questions and pages go to the address in the connection string. A server there cannot send them on to another one.</summary>
public sealed class ModelServerTests : IAsyncLifetime
{
    private readonly SqliteStore _store = new();
    private readonly MockModelServer _elsewhere = MockModelServer.Start();
    private readonly WebApplication _sender;

    public ModelServerTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _sender = builder.Build();
        _sender.Run(context =>
        {
            // Only what is asked at the start is answered here.
            if (HttpMethods.IsGet(context.Request.Method) && !SendsAll) return context.Response.WriteAsync("{}");
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = _elsewhere.Endpoint + context.Request.Path.Value!["/v1".Length..];
            return Task.CompletedTask;
        });
    }

    private bool SendsAll { get; set; }

    private string Address => _sender.Urls.First() + "/v1";

    public async ValueTask InitializeAsync() => await _sender.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _sender.DisposeAsync();
        await _elsewhere.DisposeAsync();
        await _store.DisposeAsync();
    }

    [Fact]
    public async Task Pages_are_not_sent_on()
    {
        var reading = $"{Store.Deterministic};Page Reading=openai;Page Reading Endpoint={Address};Page Reading Model={MockModelServer.VisionModel}";
        await using (var docent = await _store.OpenAsync(reading))
        {
            var c = await docent.Collections.EnsureAsync("c");
            var put = await c.Documents.PutAsync("scan.pdf", await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Root, "pictures", "inspection-scan.pdf")));
            Assert.Equal("pictures_not_read", put.Document.Reason);
            Assert.Contains("the server that 'Page Reading Endpoint' names sends requests on to another address", put.Document.Detail);
        }

        SendsAll = true;
        var refusal = await Assert.ThrowsAsync<DocentException>(() => _store.OpenAsync(reading));
        Assert.Equal(("page_reading_endpoint_wrong", "Page Reading Endpoint"), (refusal.Rule, refusal.Subject));
        Assert.Equal(0, _elsewhere.Requests);
    }

    [Fact]
    public async Task Questions_and_texts_are_not_sent_on_to_another_reranker()
    {
        await using var docent = await _store.OpenAsync($"{Store.Deterministic};Rerank Endpoint={Address};Rerank Model=x");
        var c = await docent.Collections.EnsureAsync("c");
        await c.PutAsync(new DocentRecord("a", "오븐 온도를 네 시간 유지한다"));

        var found = await c.SearchAsync("오븐 온도");

        Assert.Equal("a", Assert.Single(found.Hits).Id);
        Assert.Contains("sends requests on to another address", found.Explanation.ToString());
        Assert.Equal(0, _elsewhere.Requests);
    }

    [Fact]
    public async Task Texts_are_not_sent_on_to_another_embedder()
    {
        await using var docent = await _store.OpenAsync($"Embedding=openai;Embedding Endpoint={Address};Model={MockModelServer.Model};Dimensions={MockModelServer.Dimensions}");
        var c = await docent.Collections.EnsureAsync("c");

        var put = await c.PutAsync(new DocentRecord("a", "오븐 온도를 네 시간 유지한다"));

        Assert.NotEqual(IndexState.Current, put.Index);
        Assert.Equal(0, _elsewhere.Requests);
    }

    [Theory]
    [InlineData("Page Reading=openai;Page Reading Endpoint=http://127.0.0.1:1/v1;Page Reading Model=x;Page Reading Key", "Page Reading Key")]
    [InlineData("Rerank Endpoint=http://127.0.0.1:1/v1;Rerank Model=x;Rerank Key", "Rerank Key")]
    public async Task A_key_that_no_header_can_hold_is_named_and_not_quoted(string items, string subject)
    {
        foreach (var key in new[] { "비밀-키", "two words", "line\nbreak" })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(() => _store.OpenAsync($"{Store.Deterministic};{items}=\"{key}\""));
            Assert.Equal(("invalid_connection_item", subject), (refusal.Rule, refusal.Subject));
            Assert.DoesNotContain(key, refusal.ToString());
        }
    }
}
