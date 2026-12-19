namespace Docent.Core;

/// <summary>Makes one order out of two.</summary>
internal static class Fusion
{
    private const int FusionConstant = 60;

    /// <summary>
    /// Reciprocal rank fusion: the legs' scores have different scales, their orders do not. When two legs disagree
    /// symmetrically the fused scores tie, and the candidate that holds the query's own words goes first.
    /// </summary>
    public static List<Candidate> Fuse(Legs legs)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < legs.Keyword.Count; i++) words.TryAdd(legs.Keyword[i].Id, i);
        foreach (var leg in new[] { legs.Vector, legs.Keyword })
            for (var i = 0; i < leg.Count; i++)
                scores[leg[i].Id] = scores.GetValueOrDefault(leg[i].Id) + 1.0 / (FusionConstant + i + 1);
        return [.. scores.Select(s => new Candidate(s.Key, s.Value))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => words.GetValueOrDefault(c.Id, int.MaxValue))
            .ThenBy(c => c.Id, StringComparer.Ordinal)];
    }
}
