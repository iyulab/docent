using Docent.Core;
using Xunit;

namespace Docent.Tests;

public sealed class FusionTests
{
    [Fact]
    public void Equal_fused_scores_put_the_record_with_the_query_words_first() =>
        Assert.Equal(["b", "a"], Order(new Legs([new("a", 0.9), new("b", 0.8)], [new("b", 5), new("a", 4)]), "three english words"));

    [Fact]
    public void Reading_the_legs_further_only_adds_to_the_end()
    {
        Legs Read(int depth) => new(
            [.. Enumerable.Range(0, depth).Select(i => new Candidate($"r{i * 7 % 401:000}", 1 - i * 0.002))],
            [.. Enumerable.Range(0, depth).Select(i => new Candidate($"r{i * 11 % 401:000}", 30.0 / (i + 1)))]);

        var near = Fusion.Fuse(Read(50), "budget review of the quarter").Where(c => c.Score > 0).ToList();
        var far = Fusion.Fuse(Read(400), "budget review of the quarter");

        Assert.True(near.Count > 50);
        Assert.Equal(near, far.Take(near.Count));
        Assert.All(far, c => Assert.InRange(c.Score, 0, 1));
    }

    [Fact]
    public void Short_queries_trust_the_words_and_questions_the_meaning()
    {
        var legs = new Legs([new("meaning", 0.9), new("x", 0.1)], [new("words", 9), new("y", 1)]);

        Assert.Equal("words", Order(legs, "Kodavi-X2")[0]);
        Assert.Equal("meaning", Order(legs, "올해 예산은 언제 확정되나요")[0]);
    }

    [Fact]
    public void A_leg_without_candidates_leaves_the_order_to_the_other()
    {
        Assert.Equal(["a", "b"], Order(new Legs([new("a", 0.9), new("b", 0.8)], []), "budget"));
        Assert.Equal(["a"], Order(new Legs([], [new("a", 3)]), "budget"));
        Assert.Empty(Order(new Legs([], []), "budget"));
    }

    private static List<string> Order(Legs legs, string query) => [.. Fusion.Fuse(legs, query).Select(c => c.Id)];
}
