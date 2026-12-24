using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Docent.Quickstart;

/// <summary>
/// A stand-in for a server with an embedding model and a reranker. The same text always gets the same vector, and it can
/// be told to refuse texts that contain a phrase, which is how the sample makes failures without touching docent.
/// </summary>
internal sealed class MockModelServer : IAsyncDisposable
{
    public const string Model = "mock-embedding";
    public const int Dimensions = 256;
    public const string RerankModel = "mock-reranker";

    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private int _requests, _running, _mostAtOnce;

    private MockModelServer(int port, string? refuse)
    {
        Refuse = refuse;
        Endpoint = $"http://127.0.0.1:{port}/v1";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _loop = Task.Run(ServeAsync);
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

    /// <summary>How long every answer takes.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>The texts of the last request.</summary>
    public IReadOnlyList<string> LastTexts { get; private set; } = [];

    /// <summary>How many requests have arrived.</summary>
    public int Requests => _requests;

    /// <summary>The most requests that were being answered at the same time.</summary>
    public int MostAtOnce => _mostAtOnce;

    /// <summary>The last Authorization header seen, to show that the key travels only to the server.</summary>
    public string? LastAuthorization { get; private set; }

    public static MockModelServer Start(int port = 0, string? refuse = null)
    {
        if (port == 0)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        return new MockModelServer(port, refuse);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _loop;
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            _ = AnswerAsync(context);
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var running = Interlocked.Increment(ref _running);
        for (var most = _mostAtOnce; running > most; most = _mostAtOnce) Interlocked.CompareExchange(ref _mostAtOnce, running, most);
        try
        {
            await AnswerOneAsync(context);
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or IOException)
        {
            // The caller went away.
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private async Task AnswerOneAsync(HttpListenerContext context)
    {
        Interlocked.Increment(ref _requests);
        LastAuthorization = context.Request.Headers["Authorization"];
        using var request = await JsonDocument.ParseAsync(context.Request.InputStream);
        if (context.Request.Url!.AbsolutePath.EndsWith("/rerank", StringComparison.Ordinal))
        {
            await RerankAsync(context, request.RootElement);
            return;
        }

        var input = request.RootElement.GetProperty("input");
        string[] texts = input.ValueKind == JsonValueKind.Array ? [.. input.EnumerateArray().Select(t => t.GetString()!)] : [input.GetString()!];
        LastTexts = texts;
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
        object answer;
        if (Trouble is { } status)
        {
            context.Response.StatusCode = status;
            answer = new { error = new { message = "The server is in trouble.", type = "server_error" } };
        }
        else if (Refuse is { } phrase && texts.Any(t => t.Contains(phrase, StringComparison.Ordinal)))
        {
            context.Response.StatusCode = 400;
            answer = new { error = new { message = "This input is refused.", type = "invalid_request_error" } };
        }
        else
        {
            answer = new { @object = "list", model = Model, data = texts.Select((t, i) => new { @object = "embedding", index = i, embedding = Vector(t) }) };
        }

        await SendAsync(context, answer);
    }

    private async Task RerankAsync(HttpListenerContext context, JsonElement request)
    {
        if (RerankDelay > TimeSpan.Zero) await Task.Delay(RerankDelay);
        var query = Vector(request.GetProperty("query").GetString()!);
        string[] texts = [.. request.GetProperty("documents").EnumerateArray().Select(t => t.GetString()!)];
        LastReranked = texts.Length;
        if (RerankTrouble is { } status)
        {
            context.Response.StatusCode = status;
            await SendAsync(context, new { error = new { message = "The server is in trouble.", type = "server_error" } });
            return;
        }

        var results = texts.Select((t, i) => new { index = i, relevance_score = Muddled ? (i * 7 + 3) % 5 * 1e-9 : (Prefer is { } phrase && t.Contains(phrase, StringComparison.Ordinal) ? 1 : 0) + Vector(t).Zip(query, (a, b) => a * b).Sum() });
        await SendAsync(context, new { model = RerankModel, results = results.OrderByDescending(r => r.relevance_score) });
    }

    private static async Task SendAsync(HttpListenerContext context, object answer)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(answer);
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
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
