namespace Docent.Core;

/// <summary>What a reranker said: a score for each text, or why there is none.</summary>
internal sealed record RerankScores(IReadOnlyList<double>? Values, string? Problem);

/// <summary>Judges texts against a query. A failure is an answer, for a search goes on without it.</summary>
internal interface IReranker : IAsyncDisposable
{
    string Model { get; }

    /// <summary>How many of the first results are judged.</summary>
    int Depth { get; }

    Task<RerankScores> ScoreAsync(string query, IReadOnlyList<string> texts, CancellationToken ct);
}

/// <summary>Puts the first results of a search in the order a reranker gives.</summary>
internal static class Reranking
{
    /// <summary>How much of a text is judged, in characters. More than a passage has; a long record is judged by its beginning.</summary>
    private const int MaxText = 4_000;

    /// <summary>
    /// Orders the first <see cref="IReranker.Depth"/> hits anew; the others follow as they were. That many whatever the
    /// search asks for, so that asking for more does not reorder what a smaller request gets. Those the query
    /// names stay before the others: a model sees hardly any difference between rows that differ in one digit.
    /// </summary>
    public static async Task<(IReadOnlyList<T> Hits, RerankReport? Report)> OrderAsync<T>(IReranker? reranker, string query, IReadOnlyList<T> hits, Func<T, string> text, Func<T, double, T> scored, Func<T, bool> named, CancellationToken ct)
    {
        if (reranker is null || hits.Count == 0) return (hits, null);
        var first = hits.Take(reranker.Depth).ToArray();
        var (scores, problem) = await reranker.ScoreAsync(query, [.. first.Select(hit => Beginning(text(hit)))], ct).ConfigureAwait(false);
        if (scores is null) return (hits, new RerankReport(reranker.Model, 0, problem));

        // The sort is stable: equal scores keep the order they had.
        var judged = first.Select((hit, i) => (Hit: hit, Score: scores[i])).OrderByDescending(h => named(h.Hit)).ThenByDescending(h => h.Score).Select(h => scored(h.Hit, h.Score));
        return ([.. judged, .. hits.Skip(first.Length)], new RerankReport(reranker.Model, first.Length, null));
    }

    private static string Beginning(string text) => text.Length <= MaxText ? text : text[..(char.IsHighSurrogate(text[MaxText - 1]) ? MaxText - 1 : MaxText)];
}
