namespace Docent.Core;

/// <summary>Makes one order out of two.</summary>
internal static class Fusion
{
    private const int FusionConstant = 60;

    /// <summary>How many of a leg's first candidates set its scale. Past them a leg adds nothing to a candidate.</summary>
    private const int Head = 50;

    /// <summary>
    /// Adds the two legs' scores, each brought to a scale of its own first: 1 for the leg's best candidate, 0 for its
    /// fiftieth and everything after. So the scale does not move with how far a leg was read. How much each leg counts
    /// follows from the query. Candidates with equal sums, such as those neither leg has among its first, keep the
    /// order their ranks give.
    /// <para>
    /// The keyword leg holds only what matched a word, so being in it means something even for its last candidate.
    /// When it ends before its fiftieth, its zero lies below that last one: at no match at all for a single
    /// candidate, and nearer to the last score the closer the leg came to fifty, where the two rules meet. The vector
    /// leg holds whatever is nearest, so its last candidate is simply the farthest one and stays at 0.
    /// </para>
    /// </summary>
    public static List<Candidate> Fuse(Legs legs, string query)
    {
        var vector = VectorWeight(query);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        Add(legs.Vector, vector, matchesOnly: false);
        Add(legs.Keyword, 1 - vector, matchesOnly: true);
        return [.. ByRank(legs).Select(id => new Candidate(id, scores[id])).OrderByDescending(c => c.Score)];

        void Add(IReadOnlyList<Candidate> leg, double weight, bool matchesOnly)
        {
            if (leg.Count == 0) return;
            var head = Math.Min(leg.Count, Head);
            var (top, low) = (leg[0].Score, leg[head - 1].Score);
            if (matchesOnly && low > 0) low *= (head - 1.0) / (Head - 1);
            for (var i = 0; i < leg.Count; i++)
            {
                var scaled = top > low ? Math.Clamp((leg[i].Score - low) / (top - low), 0, 1) : i < Head ? 1 : 0;
                scores[leg[i].Id] = scores.GetValueOrDefault(leg[i].Id) + weight * scaled;
            }
        }
    }

    /// <summary>
    /// The vector leg's share. One or two words are most often a name or an identifier, which the words find; more are
    /// a question, which the meaning finds better.
    /// </summary>
    private static double VectorWeight(string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words <= 2) return 0.4;
        if (query.Any(c => c is >= '\uAC00' and <= '\uD7A3')) return 0.6;
        return words <= 5 ? 0.5 : 0.6;
    }

    /// <summary>
    /// Reciprocal rank fusion, which settles ties. When two legs disagree symmetrically its scores tie as well, and the
    /// candidate that holds the query's own words goes first.
    /// </summary>
    private static IEnumerable<string> ByRank(Legs legs)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < legs.Keyword.Count; i++) words.TryAdd(legs.Keyword[i].Id, i);
        foreach (var leg in new[] { legs.Vector, legs.Keyword })
            for (var i = 0; i < leg.Count; i++)
                scores[leg[i].Id] = scores.GetValueOrDefault(leg[i].Id) + 1.0 / (FusionConstant + i + 1);
        return scores.OrderByDescending(s => s.Value)
            .ThenBy(s => words.GetValueOrDefault(s.Key, int.MaxValue))
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => s.Key);
    }
}
