using System.Text;
using Docent.Core;
using Docent.Quickstart;
using Docent.Readers;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteSheetTests : SheetTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresSheetTests(PostgresServer server) : SheetTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class RemoteSqliteSheetTests : SheetTests
{
    private protected override Store Store { get; } = new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresSheetTests(PostgresServer server) : SheetTests
{
    private protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));
}

/// <summary>A passage of a workbook says which cells it is, and its headers are told beside it, whatever the store.</summary>
public abstract class SheetTests : IAsyncDisposable
{
    private readonly TemporaryFolder _folder = new();

    private protected abstract Store Store { get; }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Rows_are_found_by_their_headers_and_comments_are_told_apart()
    {
        File.Copy(Path.Combine(SampleDocuments.Root, "sheets", "valves-2026.xlsx"), _folder.At("valves-2026.xlsx"));
        await using var docent = await Store.OpenAsync();
        var c = await docent.Collections.EnsureAsync("c");
        var synced = await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal(("partial", "1 hidden sheet was left out: 원가"), (synced.Changes[0].Document.Reason, synced.Changes[0].Document.Detail));

        var stock = (await c.Documents.SearchAsync("PTFE 재고", top: 1)).Passages[0];
        Assert.Equal(("예비품", "A2:D4", "품목 | 규격 | 재고 | 단가", "A1:D1", PassagePart.Body), (stock.Sheet, stock.Cells, stock.ColumnHeaders, stock.HeaderCells, stock.Part));
        Assert.DoesNotContain("재고", stock.Text);
        Assert.Equal("sheet 예비품, A2:D4", stock.Place);
        Assert.Contains("under: 품목 | 규격 | 재고 | 단가   (A1:D1)", stock.ToString());
        Assert.Equal(stock.ToString(), (await c.Documents.ReadAsync(stock.Location)).Passage.ToString());

        var comment = (await c.Documents.SearchAsync("핸들이 뻑뻑하니 윤활제를 챙긴다", top: 1)).Passages[0];
        Assert.Equal(("점검표", "B6", PassagePart.Comment, "sheet 점검표, comment on B6"), (comment.Sheet, comment.Cells, comment.Part, comment.Place));

        var document = (await c.Documents.GetAsync("valves-2026.xlsx"))!;
        Assert.All(document.Passages, p => Assert.Equal(document.Text[p.Start..p.End], p.Text));
        Assert.DoesNotContain("외주", document.Text);
    }

    [Fact]
    public async Task A_change_in_nothing_but_the_headers_is_followed()
    {
        await using var docent = await Store.OpenAsync();
        var c = await docent.Collections.EnsureAsync("c");
        Write("단가");
        await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal("품목 | 단가", (await c.Documents.SearchAsync("볼트", top: 1)).Passages[0].ColumnHeaders);

        // The text of the rows is the same, and so are their cells: only what stands above them is not.
        Write("할인가");
        Assert.Equal(1, (await c.Documents.SyncFolderAsync(_folder.Path)).Changed);
        Assert.Equal("품목 | 할인가", (await c.Documents.SearchAsync("볼트", top: 1)).Passages[0].ColumnHeaders);

        void Write(string header)
        {
            File.WriteAllBytes(_folder.At("a.xlsx"), Workbook.Write(("표", [["품목", header], ["볼트", "1200"], ["너트", "300"]])));
            _folder.Age("a.xlsx");
        }
    }
}

/// <summary>What is taken out of a workbook, and how its rows are cut into passages.</summary>
public sealed class SheetReaderTests
{
    [Fact]
    public void The_old_and_the_new_format_say_the_same_whatever_the_ending()
    {
        var contents = new[] { "xlsx", "xls" }.Select(e => File.ReadAllBytes(Path.Combine(SampleDocuments.Root, "sheets", "valves-2026." + e))).ToArray();
        var seen = (from content in contents from ending in new[] { ".xlsx", ".xls" } select FileReaders.For("a" + ending).Read(content)).ToList();

        Assert.All(seen, r => Assert.Equal((seen[0].Text, seen[0].Detail), (r.Text, r.Detail)));
        Assert.All(seen, r => Assert.Equal(Places(seen[0], 1000), Places(r, 1000)));
        Assert.Contains("| V-13 | 9 | 66% | 2026-04-08 | 정비 2팀", seen[0].Text);
        Assert.Contains("| 합계 | 192", seen[0].Text);
    }

    [Fact]
    public void Headers_are_the_first_full_row_of_words()
    {
        Assert.Equal("A3:C3 번호 | 밸브 | 담당", Above([["밸브 점검표", "", ""], [], ["번호", "밸브", "담당"], ["1", "V-1", "김"], ["2", "V-2", "이"], ["3", "V-3", "박"]]));

        // A title of two cells over a wide table is no header row, though it is words only.
        Assert.Equal("A2:D2 품목 | 규격 | 재고 | 단가", Above([["점검표", "2팀"], ["품목", "규격", "재고", "단가"], ["볼트", "M16", "860", "1200"], ["너트", "", "4", ""], ["못", "", "7", ""]]));

        // Numbers from the first row on: nothing is made up.
        Assert.Null(Above([["1", "2"], ["3", "4"], ["5", "6"]]));

        static string? Above(string[][] rows)
        {
            var read = Read(rows);
            var last = Assert.Single(new Splitter(1000, null).Split(read).TakeLast(1)).Origin!;
            return last.ColumnHeaders is null ? null : $"{last.HeaderCells} {last.ColumnHeaders}";
        }
    }

    [Theory]
    [InlineData(120)]
    [InlineData(1000)]
    public void Passages_end_where_rows_end_and_a_widerow_where_a_cell_ends(int max)
    {
        var wide = Enumerable.Range(1, 90).Select(i => $"값 {i}번").ToArray();
        var read = Read([.. Enumerable.Range(1, 30).Select(i => new[] { $"설비 {i}", "", $"{i * 10}", "정상" }), wide]);
        var passages = new Splitter(max, null).Split(read);

        Assert.All(passages, p => Assert.InRange(p.End - p.Start, 1, max));
        Assert.All(passages, p => Assert.Matches("^A?[A-Z]+\\d+(:A?[A-Z]+\\d+)?$", p.Origin!.Cells!));
        var cells = Workbook.Range(passages[0].Origin!.Cells!);
        Assert.Equal((1, 1), (cells.FirstColumn, cells.FirstRow));
        Assert.All(passages.Where(p => Workbook.Range(p.Origin!.Cells!) is var r && r.LastRow > r.FirstRow), p => Assert.True(p.Start == 0 || read.Text[p.Start - 1] == '\n'));

        // Every value is in one passage, and no passage joins the end of one row to the start of another.
        var said = passages.SelectMany(p => read.Text[p.Start..p.End].Split(['|', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();
        Assert.Equal((30 * 3) + 90, said.Count);
        Assert.Equal(max == 1000, passages.Count(p => Workbook.Range(p.Origin!.Cells!).FirstRow == 31) == 1);
    }

    [Fact]
    public void What_is_searched_with_a_passage_counts_for_the_tokens_the_model_takes()
    {
        var meter = new TokenMeter(60, true, text => Encoding.UTF8.GetByteCount(text) / 3 + 2);
        string[] headers = [.. Enumerable.Range(1, 8).Select(i => $"긴 열 머리글 {i}번")];
        var read = Read([headers, .. Enumerable.Range(1, 20).Select(i => Enumerable.Range(1, 8).Select(c => $"{i * c}").ToArray())]);

        Assert.All(new Splitter(1000, meter).Split(read), p => Assert.InRange(meter.Count($"{p.SearchText}\n{read.Text[p.Start..p.End]}"), 1, 60));
    }

    private static Extraction Read(string[][] rows) => FileReaders.For("a.xlsx").Read(Workbook.Write(("표", rows)));

    private static IEnumerable<(int, int, PassageOrigin?, string?)> Places(Extraction read, int max) => new Splitter(max, null).Split(read).Select(p => (p.Start, p.End, p.Origin, p.SearchText));
}
