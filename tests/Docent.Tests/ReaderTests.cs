using System.Reflection;
using System.Text;
using Docent.Core;
using Docent.Readers;
using Xunit;

namespace Docent.Tests;

/// <summary>What readers take out of files is what the author wrote, no more and no less.</summary>
public sealed class ReaderTests
{
    [Theory]
    [InlineData("공정/oven-manual.pdf")]
    [InlineData("공정/mold-check.docx")]
    [InlineData("인사/travel-cost.doc")]
    [InlineData("인사/leave-rule.hwpx")]
    [InlineData("안전/protective-gear.md")]
    [InlineData("parking-notice.txt")]
    [InlineData("old-notice.txt")]
    public void The_extraction_is_the_manuscript(string name)
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, name));

        Assert.Null(read.Reason);
        var lines = SampleDocuments.Lines(Path.GetFileNameWithoutExtension(name), marked: !name.EndsWith(".txt", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.Contains(l, read.Text));

        // A PDF file does not say where a paragraph ends, and the picture in the Markdown file has a caption of its own.
        if (name.EndsWith(".md", StringComparison.Ordinal)) lines = [.. lines, "보호구 그림"];
        Assert.Equal(string.Join(' ', lines), string.Join(' ', read.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    [Theory]
    [InlineData("공정/oven-manual.pdf")]
    [InlineData("공정/mold-check.docx")]
    [InlineData("인사/travel-cost.doc")]
    [InlineData("인사/leave-rule.hwpx")]
    [InlineData("안전/protective-gear.md")]
    public void Headings_are_known_as_such(string name)
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, name));

        var expected = File.ReadAllLines(Path.Combine(SampleDocuments.Root, "manuscripts", Path.GetFileNameWithoutExtension(name) + ".txt")).Where(l => l.StartsWith('#')).Select(l => l.TrimStart('#').Trim()).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, read.Blocks.Where(b => b.Heading > 0).Select(b => read.Text[b.Start..b.End]));
    }

    [Fact]
    public void Pages_are_the_pages_of_the_file()
    {
        var read = Read(Path.Combine(SampleDocuments.Readable, "공정/oven-manual.pdf"));

        Assert.Equal(2, read.Blocks.Single(b => read.Text[b.Start..b.End].Contains("150 ℃")).Page);
        Assert.Equal(3, read.Blocks.Single(b => read.Text[b.Start..b.End].Contains("119")).Page);
    }

    [Theory]
    [InlineData("line-scan.pdf", "no_text")]
    [InlineData("half-scanned.pdf", "partial")]
    [InlineData("contract.pdf", "encrypted")]
    [InlineData("old-report.docx", "damaged")]
    [InlineData("price-list.xlsx", "unsupported")]
    [InlineData("empty.txt", "empty")]
    [InlineData("blank.docx", "no_text")]
    public void What_cannot_be_read_has_its_reason(string name, string reason)
    {
        var read = Read(Path.Combine(SampleDocuments.Unreadable, name));

        Assert.Equal(reason, read.Reason);
        Assert.NotEmpty(read.Detail!);
        Assert.Equal(reason == "partial", read.Text.Length > 0);
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".docx")]
    [InlineData(".doc")]
    [InlineData(".hwpx")]
    [InlineData(".hwp")]
    public void Any_bytes_give_a_reason_not_an_exception(string extension)
    {
        Assert.Equal(DocumentReason.Empty, FileReaders.For("x" + extension).Read([]).Reason);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("x" + extension).Read("this is not it at all"u8.ToArray()).Reason);
        var random = new byte[5000];
        new Random(7).NextBytes(random);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("x" + extension).Read(random).Reason);
    }

    [Fact]
    public void A_reader_this_machine_lacks_is_no_fault_of_the_file()
    {
        var reader = FileReaders.With<ReaderTests>("somelib", _ => throw new DllNotFoundException());
        var refusal = Assert.Throws<DocentException>(() => reader.Read([1]));
        Assert.Equal((DocentErrorKind.Unavailable, "reader_not_available", "somelib"), (refusal.Kind, refusal.Rule, refusal.Subject));
    }

    [Fact]
    public void Text_is_kept_to_the_character()
    {
        var text = "\uFEFF첫 줄 \r\n\r\n  둘째 줄\t끝\r\n";
        var read = FileReaders.For("a.txt").Read(Encoding.UTF8.GetBytes(text));

        Assert.Equal(text[1..], read.Text);
        Assert.Equal(DocumentReason.Damaged, FileReaders.For("a.txt").Read([0x50, 0, 0x4B, 1]).Reason);
        Assert.Equal("가나", FileReaders.For("a.txt").Read([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("가나")]).Text);
    }

    [Fact]
    public void Markdown_loses_its_marks_and_keeps_its_words()
    {
        var read = FileReaders.For("a.md").Read("""
            ---
            title: 점검표
            ---
            # 점검 *순서*

            1. 전원을 끈다
            2. **덮개**를 연다 [그림](a.png)
               - 나사 `M4` 넷

            <!-- 보이지 않는 말 --> 뒤의 말

            | 항목 | 값 |
            |---|---|
            | 압력 | 3 \| 4 |

            ![그림 설명](b.png)

                x = a*b*c
            """u8.ToArray());

        Assert.Equal(["title: 점검표", "점검 순서", "1. 전원을 끈다", "2. 덮개를 연다 그림", "나사 M4 넷", "뒤의 말", "항목 | 값", "압력 | 3 | 4", "그림 설명", "x = a*b*c"], read.Blocks.Select(b => read.Text[b.Start..b.End]));
    }

    [Fact]
    public void Readers_stay_behind_the_package_that_has_them()
    {
        string[] libraries = ["Unpdf.Net", "Undoc.Net", "Unhwp.Net", "Markdig"];
        Assert.DoesNotContain(typeof(DocentClient).Assembly.GetReferencedAssemblies(), a => libraries.Contains(a.Name));

        foreach (var type in typeof(DocentFiles).Assembly.GetExportedTypes())
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Assert.All(Types(member), t => Assert.True(t.Assembly == typeof(object).Assembly || t.Assembly.GetName().Name!.StartsWith("Docent", StringComparison.Ordinal) || t.Assembly.GetName().Name!.StartsWith("System", StringComparison.Ordinal), $"{type.Name}.{member.Name} shows {t}"));
    }

    private static IEnumerable<Type> Types(MemberInfo member) => member switch
    {
        MethodInfo m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType),
        ConstructorInfo c => c.GetParameters().Select(p => p.ParameterType),
        PropertyInfo p => [p.PropertyType],
        _ => [],
    };

    private static Extraction Read(string path) => FileReaders.For(path).Read(File.ReadAllBytes(path));
}
