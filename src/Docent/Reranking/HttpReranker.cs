using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Docent.Core;

namespace Docent.Reranking;

/// <summary>
/// A reranker behind the <c>rerank</c> address that many model servers share: a query and texts go in, a score for each
/// comes out. A search does not depend on it, so a failure is an answer here, not an exception.
/// </summary>
internal sealed class HttpReranker : IReranker
{
    public const int StandardDepth = 20;
    public static readonly TimeSpan StandardTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How much of a text is judged, in characters. More than a passage has; a long record is judged by its beginning.</summary>
    private const int MaxText = 4_000;

    /// <summary>How long a server that did not answer in time is left alone, so that not every search waits for it.</summary>
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly string _address;
    private long _restUntil;

    public HttpReranker(string endpoint, string? key, string model, int depth, TimeSpan timeout)
    {
        (_address, Model, Depth) = (endpoint.TrimEnd('/') + "/rerank", model, depth);
        _http = new HttpClient { Timeout = timeout };
        if (key is not null) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public string Model { get; }

    public int Depth { get; }

    public async Task<RerankScores> ScoreAsync(string query, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var left = Interlocked.Read(ref _restUntil) - Environment.TickCount64;
        if (left > 0) return new RerankScores(null, $"it did not answer in time a moment ago and is asked again in {left / 1000 + 1} s");
        try
        {
            using var answer = await _http.PostAsJsonAsync(_address, new { model = Model, query, documents = texts.Select(Beginning), top_n = texts.Count, return_documents = false }, ct).ConfigureAwait(false);
            if (!answer.IsSuccessStatusCode) return new RerankScores(null, $"the server answered HTTP {(int)answer.StatusCode}");
            await using var body = await answer.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return Read(await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false), texts.Count) is { } scores
                ? new RerankScores(scores, null)
                : new RerankScores(null, "the server's answer does not hold a score for each text");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _restUntil, Environment.TickCount64 + (long)Rest.TotalMilliseconds);
            return new RerankScores(null, $"the server did not answer within {_http.Timeout.TotalSeconds:0.#} s");
        }
        catch (HttpRequestException)
        {
            return new RerankScores(null, "the server did not answer");
        }
        catch (JsonException)
        {
            return new RerankScores(null, "the server's answer is not JSON");
        }
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string Beginning(string text) => text.Length <= MaxText ? text : text[..(char.IsHighSurrogate(text[MaxText - 1]) ? MaxText - 1 : MaxText)];

    private static double[]? Read(JsonDocument body, int count)
    {
        using (body)
        {
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return null;
            var scores = new double?[count];
            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("index", out var at) || !at.TryGetInt32(out var index) || index < 0 || index >= count) return null;
                if (!result.TryGetProperty("relevance_score", out var score) && !result.TryGetProperty("score", out score)) return null;
                if (score.ValueKind != JsonValueKind.Number) return null;
                scores[index] = score.GetDouble();
            }

            return scores.All(s => s is { } known && double.IsFinite(known)) ? [.. scores.Select(s => s!.Value)] : null;
        }
    }
}
