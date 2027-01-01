using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Docent.Quickstart;

/// <summary>What the mock vision model answers instead of what it sees.</summary>
/// <param name="Text">Its words.</param>
/// <param name="Status">The status of the answer.</param>
/// <param name="Delay">How long it takes.</param>
internal sealed record Blunder(string Text = "", int Status = 200, TimeSpan Delay = default);

/// <summary>
/// A stand-in for a server with an embedding model, a reranker and a model that reads pictures. The same text always gets the same vector, and it can
/// be told to refuse texts that contain a phrase, which is how the sample makes failures without touching docent.
/// </summary>
internal sealed class MockModelServer : IAsyncDisposable
{
    public const string Model = "mock-embedding";
    public const int Dimensions = 256;
    public const string RerankModel = "mock-reranker";
    public const string VisionModel = "mock-vision";

    private readonly WebApplication _app;
    private int _requests, _running, _mostAtOnce, _pictures;

    private MockModelServer(int port, string? refuse)
    {
        Refuse = refuse;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        _app = builder.Build();
        _app.Run(AnswerAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        Endpoint = $"{_app.Urls.First()}/v1";
    }

    public string Endpoint { get; }

    /// <summary>Texts that contain this are refused with HTTP 400.</summary>
    public string? Refuse { get; set; }

    /// <summary>When set, every request is answered with this status, as a server in trouble does.</summary>
    public int? Trouble { get; set; }

    /// <summary>The reranker puts texts that contain this first, whatever the question. Otherwise the more characters a text shares with the question, the higher it stands.</summary>
    public string? Prefer { get; set; }

    /// <summary>When set, the reranker gives scores that have nothing to do with the texts.</summary>
    public bool Muddled { get; set; }

    /// <summary>When set, the reranker answers with this status.</summary>
    public int? RerankTrouble { get; set; }

    /// <summary>How long every answer of the reranker takes.</summary>
    public TimeSpan RerankDelay { get; set; }

    /// <summary>How many texts the reranker was given last.</summary>
    public int LastReranked { get; private set; }

    /// <summary>Gives the words in a picture, for the model that reads them.</summary>
    public Func<byte[], Task<string>>? Sight { get; set; }

    /// <summary>Told what a picture says, it may give another answer than that.</summary>
    public Func<string, Blunder?>? Blunders { get; set; }

    /// <summary>When set, whoever comes without this key is refused.</summary>
    public string? Key { get; set; }

    /// <summary>How many pictures the model was shown.</summary>
    public int Pictures => _pictures;

    /// <summary>How long every answer takes.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>When set, only this text gets its vector; all others wait until it is taken back, for 30 seconds at most.</summary>
    public string? Only { get; set; }

    /// <summary>The texts of the last request.</summary>
    public IReadOnlyList<string> LastTexts { get; private set; } = [];

    /// <summary>How many requests have arrived.</summary>
    public int Requests => _requests;

    /// <summary>The most requests that were being answered at the same time.</summary>
    public int MostAtOnce => _mostAtOnce;

    /// <summary>The last Authorization header seen, to show that the key travels only to the server.</summary>
    public string? LastAuthorization { get; private set; }

    public static MockModelServer Start(int port = 0, string? refuse = null) => new(port, refuse);

    /// <summary>Goes away at once, whoever still waits for an answer.</summary>
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(new CancellationToken(canceled: true));
        await _app.DisposeAsync();
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var running = Interlocked.Increment(ref _running);
        for (var most = _mostAtOnce; running > most; most = _mostAtOnce) Interlocked.CompareExchange(ref _mostAtOnce, running, most);
        try
        {
            await AnswerOneAsync(context);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private async Task AnswerOneAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requests);
        LastAuthorization = context.Request.Headers.Authorization;
        if (Key is not null && LastAuthorization != "Bearer " + Key)
        {
            await SendAsync(context, new { error = new { message = "The key is wrong.", type = "invalid_request_error" } }, 401);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method))
        {
            if (context.Request.Path.Value == "/v1/models") await SendAsync(context, new { @object = "list", data = new[] { new { id = Model }, new { id = RerankModel }, new { id = VisionModel } } });
            else context.Response.StatusCode = 404;
            return;
        }

        using var request = await JsonDocument.ParseAsync(context.Request.Body);
        if (context.Request.Path.Value!.EndsWith("/chat/completions", StringComparison.Ordinal))
        {
            await LookAsync(context, request.RootElement);
            return;
        }

        if (context.Request.Path.Value!.EndsWith("/rerank", StringComparison.Ordinal))
        {
            await RerankAsync(context, request.RootElement);
            return;
        }

        var input = request.RootElement.GetProperty("input");
        string[] texts = input.ValueKind == JsonValueKind.Array ? [.. input.EnumerateArray().Select(t => t.GetString()!)] : [input.GetString()!];
        LastTexts = texts;
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
        for (var i = 0; i < 1500 && Only is { } only && !texts.SequenceEqual([only]); i++) await Task.Delay(20);
        if (Trouble is { } status) await SendAsync(context, new { error = new { message = "The server is in trouble.", type = "server_error" } }, status);
        else if (Refuse is { } phrase && texts.Any(t => t.Contains(phrase, StringComparison.Ordinal))) await SendAsync(context, new { error = new { message = "This input is refused.", type = "invalid_request_error" } }, 400);
        else await SendAsync(context, new { @object = "list", model = Model, data = texts.Select((t, i) => new { @object = "embedding", index = i, embedding = Vector(t) }) });
    }

    private async Task LookAsync(HttpContext context, JsonElement request)
    {
        Interlocked.Increment(ref _pictures);
        var address = request.GetProperty("messages")[0].GetProperty("content").EnumerateArray().Single(c => c.GetProperty("type").GetString() == "image_url").GetProperty("image_url").GetProperty("url").GetString()!;
        var seen = await Sight!(Convert.FromBase64String(address["data:image/png;base64,".Length..]));
        var answer = Blunders?.Invoke(seen) ?? new Blunder(seen.Length == 0 ? "NO TEXT" : seen);
        if (answer.Delay > TimeSpan.Zero) await Task.Delay(answer.Delay, context.RequestAborted);
        await SendAsync(context, new { model = VisionModel, choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = answer.Text } } } }, answer.Status);
    }

    private async Task RerankAsync(HttpContext context, JsonElement request)
    {
        if (RerankDelay > TimeSpan.Zero) await Task.Delay(RerankDelay, context.RequestAborted);
        var query = Vector(request.GetProperty("query").GetString()!);
        string[] texts = [.. request.GetProperty("documents").EnumerateArray().Select(t => t.GetString()!)];
        LastReranked = texts.Length;
        if (RerankTrouble is { } status)
        {
            await SendAsync(context, new { error = new { message = "The server is in trouble.", type = "server_error" } }, status);
            return;
        }

        var results = texts.Select((t, i) => new { index = i, relevance_score = Muddled ? (i * 7 + 3) % 5 * 1e-9 : (Prefer is { } phrase && t.Contains(phrase, StringComparison.Ordinal) ? 1 : 0) + Vector(t).Zip(query, (a, b) => a * b).Sum() });
        await SendAsync(context, new { model = RerankModel, results = results.OrderByDescending(r => r.relevance_score) });
    }

    private static Task SendAsync(HttpContext context, object answer, int status = 200)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(answer);
    }

    /// <summary>Counts pairs of neighbouring characters, so that texts with common words are close.</summary>
    private static float[] Vector(string text)
    {
        var vector = new float[Dimensions];
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]) || char.IsWhiteSpace(text[i + 1])) continue;
            var hash = 2166136261u;
            foreach (var b in Encoding.UTF8.GetBytes(text.Substring(i, 2))) hash = (hash ^ b) * 16777619u;
            vector[hash % Dimensions] += 1;
        }

        var length = MathF.Sqrt(vector.Sum(v => v * v));
        if (length == 0) vector[0] = length = 1;
        return [.. vector.Select(v => v / length)];
    }
}
