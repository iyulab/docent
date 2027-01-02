using Docent.Core;
using Xunit;

namespace Docent.Tests;

public sealed class FusionTests
{
    [Fact]
    public void Equal_fused_scores_put_the_record_with_the_query_words_first()
    {
        // Each is the best of one leg and the fiftieth of the other, so their sums are equal. The legs share one more.
        List<Candidate> Leg(string first, string last, int shared, double top, double step) =>
            [new(first, top), .. Enumerable.Range(1, 48).Select(i => new Candidate(i == shared ? "shared" : $"{first}{i:00}", top - i * step)), new(last, top - 49 * step)];

        Assert.Equal(["b", "a"], Order(new Legs(Leg("a", "b", 48, 0.9, 0.001), Leg("b", "a", 9, 50, 1)), "three english words").Take(2));
    }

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

    [Theory]
    [InlineData("E-4102가 뜨면 어떻게 하나요", "Turn it off when E-4102 appears.", 1, "words")]
    [InlineData("e-4102가 뜨면 어떻게 하나요", "E-4102에서는 전원을 끈다.", 10, "words")]
    [InlineData("2024년 E-4102가 뜨면 어떻게 하나요", "E-4102 (2024)", 1, "words")]
    [InlineData("E-4102가 뜨면 어떻게 하나요", "E-4102", 11, "meaning")] // many passages hold it: it tells none of them apart
    [InlineData("E-4102가 뜨면 어떻게 하나요", "E-41020 and SE-4102", 1, "meaning")] // other codes
    [InlineData("E-4102가 뜨면 어떻게 하나요", "뜨면 끈다", 1, "meaning")] // no passage holds it
    [InlineData("EasyShare는 어디에 쓰는 건가요", "사진은 easyshare 로 옮긴다", 10, "words")] // a name in Latin letters
    [InlineData("EasyShare는 어디에 쓰는 건가요", "EasyShare", 11, "meaning")]
    [InlineData("EasyShare는 어디에 쓰는 건가요", "EasyShares", 1, "meaning")]
    [InlineData("OK는 언제 눌러야 하나요", "OK", 1, "meaning")] // too short for a name
    [InlineData("what does the plan say about EasyShare", "EasyShare", 1, "meaning")] // nothing sets it apart in such a question
    [InlineData("관리번호가 본관-2인 소화기는 어디에 있나요", "본관-2 | 1층 복도", 10, "words")] // Hangul and a number
    [InlineData("관리번호 본관4-6인 소화기는 어디에 있나요", "창고 | 본관4-6", 1, "words")]
    [InlineData("관리번호가 본관-2인 소화기는 어디에 있나요", "본관-2", 11, "meaning")]
    [InlineData("관리번호가 본관-2인 소화기는 어디에 있나요", "본관-21, 본관-2-1, 남본관-2, 본관 2", 1, "meaning")] // other codes
    [InlineData("규정 제3조는 무엇을 정하나요", "제3 | 제3조", 1, "meaning")] // an ordinal is no code
    [InlineData("2024년 예산은 언제 확정되나요", "2024", 1, "meaning")] // a plain number is a year or an amount
    public void A_code_in_a_question_decides_when_few_passages_hold_it(string query, string text, int holders, string first)
    {
        var legs = new Legs([new("meaning", 0.9), new("x", 0.1)],
            [.. Enumerable.Range(0, holders).Select(i => new Candidate(i == 0 ? "words" : $"w{i:00}", 9 - i * 0.1, text)), new("y", 1, "other")]);

        Assert.Equal(first, Order(legs, query)[0]);
    }

    [Theory]
    [InlineData(0, 10, "What does the plan say about the budget", 0.8)] // the legs know nothing of each other
    [InlineData(1, 10, "What does the plan say about the budget", 0.8)]
    [InlineData(2, 10, "What does the plan say about the budget", 0.6)]
    [InlineData(0, 10, "예산은 언제 확정되나요", 0.8)]
    [InlineData(0, 9, "What does the plan say about the budget", 0.6)] // few passages hold any of the words: no chance
    [InlineData(0, 10, "budget plan", 0.4)]
    [InlineData(0, 10, "What does the plan say about E-4102 here", 0.6)] // a code that few passages hold
    public void Words_that_match_by_chance_leave_the_question_to_the_meaning(int shared, int found, string query, double share)
    {
        var legs = new Legs(
            [.. Enumerable.Range(0, 60).Select(i => new Candidate($"v{i:00}", 0.9 - i * 0.001))],
            [.. Enumerable.Range(0, found).Select(i => new Candidate(i < shared ? $"v{i + 40:00}" : $"k{i:00}", 9 - i * 0.1, i == 0 ? "E-4102" : "other"))]);

        Assert.Equal(share, Fusion.Fuse(legs, query).Single(c => c.Id == "v00").Score, 9);
    }

    [Fact]
    public void A_leg_without_candidates_leaves_the_order_to_the_other()
    {
        Assert.Equal(["a", "b"], Order(new Legs([new("a", 0.9), new("b", 0.8)], []), "budget"));
        Assert.Equal(["a"], Order(new Legs([], [new("a", 3)]), "budget"));
        Assert.Empty(Order(new Legs([], []), "budget"));
    }

    [Fact]
    public void The_last_of_a_few_keyword_matches_still_counts_as_a_match()
    {
        var fused = Fusion.Fuse(new Legs([new("both", 0.9), new("none", 0.6), new("one", 0.5)], [new("both", 4), new("one", 2)]), "budget review");

        Assert.Equal(["both", "one", "none"], fused.Select(c => c.Id));
        Assert.True(fused[1].Score > 0.25);
    }

    [Fact]
    public void A_keyword_leg_that_ends_just_short_of_its_head_scores_like_one_that_reaches_it()
    {
        Legs Matches(int count) => new([], [.. Enumerable.Range(0, count).Select(i => new Candidate($"r{i:00}", 100 - i))]);

        var (short_, full) = (Fusion.Fuse(Matches(49), "budget"), Fusion.Fuse(Matches(50), "budget"));

        Assert.All(short_.Zip(full), pair => Assert.Equal(pair.First.Score, pair.Second.Score, 0.03));
        Assert.True(short_[^1].Score > 0);
    }

    private static List<string> Order(Legs legs, string query) => [.. Fusion.Fuse(legs, query).Select(c => c.Id)];
}
