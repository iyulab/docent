using System.Text.RegularExpressions;

namespace Docent.Core;

/// <summary>Makes one order out of two.</summary>
internal static partial class Fusion
{
    private const int FusionConstant = 60;

    /// <summary>How many of a leg's first candidates set its scale. Past them a leg adds nothing to a candidate.</summary>
    private const int Head = 50;

    /// <summary>The vector leg's share where the words decide.</summary>
    private const double WordsDecide = 0.4;

    /// <summary>In how many passages a code or a name may stand and still tell one from the others.</summary>
    public const int Few = 10;

    /// <summary>The vector leg's share where the words match only by chance.</summary>
    private const double MeaningDecides = 0.8;

    /// <summary>How many of the keyword leg's first candidates are looked for among the vector leg's head, and how many must be there.</summary>
    private const int Looked = 10, Shared = 2;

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
        var vector = VectorWeight(query, legs);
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
    /// a question, which the meaning finds better. A Korean question about a code, or a name in Latin letters, that only a
    /// few passages hold is about those passages, so there the words decide as well.
    /// <para>
    /// When what the words found first is nearly all strange to the vector leg, the words matched by chance, as they do
    /// when the question is in another language than the passages. Then the meaning decides. A code that few passages
    /// hold is no chance, so such a question keeps its share.
    /// </para>
    /// </summary>
    private static double VectorWeight(string query, Legs legs)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words <= 2) return WordsDecide;
        var korean = query.Any(IsHangul);
        var share = korean || words > 5 ? 0.6 : 0.5;
        if (Codes(query).Any(NamesFew)) return korean ? WordsDecide : share;
        if (korean && Names(query).Any(NamesFew)) return WordsDecide;
        return ByChance(legs) ? MeaningDecides : share;

        bool NamesFew(string code) => legs.Keyword.Count(m => m.Text is not null && Holds(m.Text, code)) is > 0 and <= Few;
    }

    /// <summary>The codes a Korean question asks about; none in another language, where it was not measured what they mean.</summary>
    public static IReadOnlyList<string> Asked(string query) => query.Any(IsHangul) ? [.. Codes(query)] : [];

    private static bool IsHangul(char c) => c is >= '\uAC00' and <= '\uD7A3';

    private static bool ByChance(Legs legs)
    {
        if (legs.Keyword.Count < Looked) return false;
        var near = legs.Vector.Take(Head).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return legs.Keyword.Take(Looked).Count(c => near.Contains(c.Id)) < Shared;
    }

    /// <summary>
    /// The query's words with both a letter and a digit, such as E-4102 or 본관-2. A plain number is left out: in a
    /// question it is mostly a year or an amount, and belongs to what the question means. So is an ordinal, such as 제3.
    /// </summary>
    private static IEnumerable<string> Codes(string query) =>
        Code().Matches(query).Select(m => m.Value).Where(w => w.Any(char.IsAsciiDigit) && w.Any(char.IsAsciiLetter))
            .Concat(HangulCode().Matches(query).Select(m => m.Value).Where(w => !(w[0] == '제' && char.IsAsciiDigit(w[1]))));

    /// <summary>
    /// The query's words of three or more Latin letters and nothing else, such as EasyShare. Only a question in another
    /// script sets them apart.
    /// </summary>
    private static IEnumerable<string> Names(string query) =>
        Code().Matches(query).Select(m => m.Value).Where(w => w.Length > 2 && w.All(char.IsAsciiLetter));

    /// <summary>
    /// Whether the code stands in the text by itself, not as a part of a longer one. Beside a code that begins with
    /// Hangul no Hangul may stand either: 남본관-2 is another one, and 본관-2호 may be.
    /// </summary>
    private static bool Holds(string text, string code)
    {
        var hangul = IsHangul(code[0]);
        for (var at = text.IndexOf(code, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(code, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + code.Length;
            if ((at == 0 || !Joins(text[at - 1])) && (end == text.Length || (!Joins(text[end]) && !(hangul && GoesOn(end))))) return true;
        }

        return false;

        bool Joins(char c) => char.IsAsciiLetterOrDigit(c) || (hangul && IsHangul(c));
        bool GoesOn(int at) => text[at] is '-' or '_' or '.' or '/' && at + 1 < text.Length && char.IsAsciiLetterOrDigit(text[at + 1]);
    }

    [GeneratedRegex("[A-Za-z0-9]+(?:[-_./]+[A-Za-z0-9]+)*")]
    private static partial Regex Code();

    [GeneratedRegex("[가-힣]+-?[0-9]+(?:[-_./][0-9]+)*(?![A-Za-z0-9])")]
    private static partial Regex HangulCode();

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
