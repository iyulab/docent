using System.Text;
using Docent.Core;
using Xunit;

namespace Docent.Tests;

public sealed class SplitterTests
{
    [Theory]
    [InlineData(20)]
    [InlineData(57)]
    [InlineData(1000)]
    public void Passages_are_slices_and_only_white_space_lies_between(int max)
    {
        var text = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"{i}번 설비는 매주 점검한다(담당 ○○○. 2026. 1. {i}. 개정! 다만 예외가 있다.  끝 👩‍👩‍👧‍👦 표시")) + "무공백".PadRight(500, '가');
        var read = Plain(text);

        var passages = new Splitter(max, null).Split(read);

        var at = 0;
        foreach (var p in passages)
        {
            Assert.True(string.IsNullOrWhiteSpace(read.Text[at..p.Start]));
            Assert.InRange(p.End - p.Start, 1, max);
            Assert.False(char.IsLowSurrogate(read.Text[p.Start]) || char.IsHighSurrogate(read.Text[p.End - 1]));
            Assert.False(char.IsWhiteSpace(read.Text[p.Start]) || char.IsWhiteSpace(read.Text[p.End - 1]));
            at = p.End;
        }

        Assert.True(string.IsNullOrWhiteSpace(read.Text[at..]));
    }

    [Fact]
    public void Passages_stop_at_sentences_and_not_inside_dates()
    {
        var read = Plain("이 규정은 2026. 1. 1. 부터 시행한다. 종전의 규정은 같은 날 폐지한다.");

        Assert.Equal(["이 규정은 2026. 1. 1. 부터 시행한다.", "종전의 규정은 같은 날 폐지한다."], Texts(read, new Splitter(30, null)));
    }

    [Fact]
    public void Tokens_bound_a_passage_when_the_model_counts_them()
    {
        var meter = new TokenMeter(12, true, text => Encoding.UTF8.GetByteCount(text) / 3 + 2);
        var read = Plain("가나다 라마바 사아자 차카타 파하가 나다라 마바사 아자차");

        var passages = new Splitter(1000, meter).Split(read);

        Assert.True(passages.Count > 1);
        Assert.All(passages, p => Assert.InRange(p.Tokens!.Value, 1, 12));
    }

    [Fact]
    public void A_passage_keeps_to_its_section_and_page()
    {
        var builder = new ExtractionBuilder();
        builder.Add("작업 표준", 1, 1);
        builder.Add("1. 준비", 2, 1);
        builder.Add("장갑을 낀다.", 0, 1);
        builder.Add("팬을 켠다.", 0, 2);
        builder.Add("2. 경화", 2, 2);
        builder.Add("온도를 올린다.", 0, 2);
        builder.Add("부록", 1, 2);
        var read = builder.Build();

        var passages = new Splitter(1000, null).Split(read);

        Assert.Equal(["작업 표준\n1. 준비\n장갑을 낀다.", "팬을 켠다.", "2. 경화\n온도를 올린다.", "부록"], Texts(read, new Splitter(1000, null)));
        Assert.Equal([1, 2, 2, 2], passages.Select(p => p.Page!.Value));
        Assert.Equal(["작업 표준 > 1. 준비", "작업 표준 > 1. 준비", "작업 표준 > 2. 경화", "부록"], passages.Select(p => string.Join(" > ", p.Headings)));
    }

    private static IEnumerable<string> Texts(Extraction read, Splitter splitter) => splitter.Split(read).Select(p => read.Text[p.Start..p.End]);

    private static Extraction Plain(string text) => new(text, [new Block(0, text.Length, 0, null)]);
}
