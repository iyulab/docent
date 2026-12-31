using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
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
        Assert.Contains("| V-13 | 9 | 66.0% | 2026-04-08 | 정비 2팀", seen[0].Text);
        Assert.Contains("| 합계 | 192", seen[0].Text);
        Assert.Contains("Cell = A5", string.Join(' ', Places(seen[0], 1000).Select(p => p.Item4)));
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

    [Fact]
    public void A_second_table_on_a_sheet_has_its_own_headers()
    {
        var read = Read([["설비 번호", "이름"], ["M-1", "프레스"], ["M-2", "오븐"], ["M-3", "건조로"], [], ["직원 연락망"], ["성명", "부서", "내선"], ["김하나", "총무", "7000"], ["이둘", "전산", "7013"], ["박셋", "경비", "7026"]]);

        var passages = new Splitter(1000, null).Split(read);

        Assert.Equal([("M-1", "설비 번호 | 이름"), ("김하나", "성명 | 부서 | 내선")],
            passages.Where(p => p.Origin!.ColumnHeaders is not null).Select(p => (read.Text[p.Start..p.End].Split(' ')[0], p.Origin!.ColumnHeaders!)));
        Assert.Equal("A8:C10", passages[^1].Origin!.Cells);
    }

    [Fact]
    public void Two_rows_of_headers_are_read_as_one()
    {
        var workbook = Edit(Workbook.Write(("표", [["구분", "상반기", "", "하반기", ""], ["", "계획", "실적", "계획", "실적"], ["내수", "31", "37", "34", "39"], ["수출", "41", "47", "44", "49"], ["위탁", "51", "57", "54", "59"]])),
            sheet => sheet.Replace("</sheetData>", "</sheetData><mergeCells count=\"3\"><mergeCell ref=\"A1:A2\"/><mergeCell ref=\"B1:C1\"/><mergeCell ref=\"D1:E1\"/></mergeCells>", StringComparison.Ordinal));

        var last = new Splitter(1000, null).Split(FileReaders.For("a.xlsx").Read(workbook))[^1].Origin!;

        Assert.Equal(("A3:E5", "A1:E2", "구분 | 상반기 계획 | 상반기 실적 | 하반기 계획 | 하반기 실적"), (last.Cells, last.HeaderCells, last.ColumnHeaders));
    }

    [Fact]
    public void What_a_merged_cell_covers_is_told_apart_from_what_is_empty()
    {
        var workbook = Edit(Workbook.Write(("표", [["팀", "설비", "점검", "비고"], ["정비 1팀", "펌프 1", "3", "양호"], ["", "펌프 2", "", ""], ["정비 2팀", "펌프 3", "5", ""]])),
            sheet => sheet.Replace("</sheetData>", "</sheetData><mergeCells count=\"2\"><mergeCell ref=\"A2:A3\"/><mergeCell ref=\"D2:D4\"/></mergeCells>", StringComparison.Ordinal));
        var read = FileReaders.For("a.xlsx").Read(workbook);

        var rows = new Splitter(1000, null).Split(read)[^1];

        Assert.Equal("정비 1팀 | 펌프 1 | 3 | 양호\n| 펌프 2\n정비 2팀 | 펌프 3 | 5", read.Text[rows.Start..rows.End]);
        Assert.Equal([new(2, 1, "정비 1팀", true, "A3"), new(2, 4, "양호", true, "D3"), new(3, 4, "양호", true, "D4")], rows.Origin!.CoveredCells!);
    }

    [Fact]
    public void Covered_places_are_told_in_the_passage_they_are_in()
    {
        var workbook = Edit(Workbook.Write(("표", [["조항", "내용", "", "비고", "담당"], ["가", "나", "", "다", "정비 1팀"], ["", "이어지는 글이 있다", "", "라", ""]])),
            sheet => sheet.Replace("</sheetData>", "</sheetData><mergeCells count=\"3\"><mergeCell ref=\"B1:C1\"/><mergeCell ref=\"A2:A3\"/><mergeCell ref=\"E2:E3\"/></mergeCells>", StringComparison.Ordinal));
        var read = FileReaders.For("a.xlsx").Read(workbook);

        var pieces = new Splitter(12, null).Split(read);

        // Column C holds nothing anywhere, so it has no place. The last row is cut in two, and the end of the line goes with the second piece.
        Assert.Equal([("이어지는 글이 있다", "A3 가"), ("라", "E3 정비 1팀")],
            pieces.Where(p => p.Origin!.Cells!.Contains('3')).Select(p => (read.Text[p.Start..p.End], string.Join(',', (p.Origin!.CoveredCells ?? []).Select(c => $"{c.Cell} {c.Text}")))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1주차")]
    public void A_merged_cell_over_empty_rows_moves_nothing_below_it(string words)
    {
        var workbook = Edit(Workbook.Write(("점검표", [["주", "기기", "횟수", "담당"], [words, "펌프 1", "3", "정비 1팀"], [], [], ["", "펌프 2", "7", "정비 2팀"], ["2주차", "펌프 3", "5", "정비 3팀"]])),
            sheet => sheet.Replace("</sheetData>", "</sheetData><mergeCells count=\"1\"><mergeCell ref=\"A2:A5\"/></mergeCells>", StringComparison.Ordinal));
        var read = FileReaders.For("a.xlsx").Read(workbook);

        var passage = Assert.Single(new Splitter(25, null).Split(read), p => read.Text[p.Start..p.End].Contains("펌프 2", StringComparison.Ordinal));

        Assert.Equal("B5:D5", passage.Origin!.Cells);
        Assert.Equal("기기 | 횟수 | 담당", passage.Origin.ColumnHeaders);
    }

    [Fact]
    public void What_a_sheet_hides_or_nobody_calculated_is_said()
    {
        var workbook = Edit(Workbook.Write(("표", [["품목", "단가", "원가"], ["볼트", "120", "77"], ["너트", "130", "88"], ["못", "140", "99"]])), sheet => sheet
            .Replace("<sheetData>", "<cols><col min=\"3\" max=\"3\" width=\"9\" hidden=\"1\"/></cols><sheetData>", StringComparison.Ordinal)
            .Replace("<row r=\"3\">", "<row r=\"3\" hidden=\"1\">", StringComparison.Ordinal)
            .Replace("<v>140</v>", "<f>B2+20</f>", StringComparison.Ordinal));

        var read = FileReaders.For("a.xlsx").Read(workbook);

        Assert.Equal("partial", read.Reason);
        Assert.Equal("1 row and 1 column of the sheet 표 are hidden and were left out; 1 formula has no result in the file, since no program calculated it", read.Detail);
        Assert.DoesNotContain("너트", read.Text);
        Assert.DoesNotContain("원가", read.Text);
        Assert.DoesNotContain("77", read.Text);
        Assert.Contains("볼트 | 120", read.Text);
    }

    [Fact]
    public void Cells_are_quoted_as_their_format_shows_them()
    {
        string[] formats = ["0.0%", "0%", "0.0", "#,##0", "0.00;[Red](0.00)", ";;;", "#,###", ";;;", "&quot;품번 &quot;@"];
        string[] values = ["0.869166666666667", "0.884825637963637", "66.4666666666667", "15230.5", "-0.03456", "4711", "0", "가린 글", "X-1"];
        var styled = Edit(Edit(Edit(Edit(Workbook.Write(("표", [["비율", "평균", "점수", "금액", "차이", "비밀", "없음", "메모", "품번"], values])),
            sheet => Regex.Replace(sheet, "r=\"([A-I])2\"", m => $"{m.Value} s=\"{m.Groups[1].Value[0] - 'A' + 1}\"")),
            types => types.Replace("</Types>", "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>", StringComparison.Ordinal), "[Content_Types].xml"),
            links => links.Replace("</Relationships>", "<Relationship Id=\"rId9\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>", StringComparison.Ordinal), "xl/_rels/workbook.xml.rels"),
            _ => $"<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><numFmts count=\"9\">{string.Concat(formats.Select((f, i) => $"<numFmt numFmtId=\"{170 + i}\" formatCode=\"{f}\"/>"))}</numFmts><cellXfs count=\"10\"><xf numFmtId=\"0\"/>{string.Concat(formats.Select((_, i) => $"<xf numFmtId=\"{170 + i}\" applyNumberFormat=\"1\"/>"))}</cellXfs></styleSheet>", "xl/styles.xml");

        var read = FileReaders.For("a.xlsx").Read(styled);

        Assert.Contains("86.9% | 88% | 66.5 | 15,231 | (0.03)", read.Text);
        Assert.EndsWith("| 품번 X-1", read.Text.Trim());
        Assert.DoesNotContain("4711", read.Text);
        Assert.DoesNotContain("가린 글", read.Text);
        Assert.Equal(("partial", "2 cells have a format that shows nothing and were left out"), (read.Reason, read.Detail));
    }

    [Fact]
    public void A_zero_that_its_sheet_does_not_show_is_no_text()
    {
        var file = Workbook.Write(("표", [["품목", "수량", "잔량"], ["볼트", "0", "120"]]));

        Assert.Contains("볼트 | 0 | 120", FileReaders.For("a.xlsx").Read(file).Text);
        var read = FileReaders.For("a.xlsx").Read(Edit(file, sheet => sheet.Replace("<sheetData>", "<sheetViews><sheetView showZeros=\"0\" workbookViewId=\"0\"/></sheetViews><sheetData>", StringComparison.Ordinal)));
        Assert.DoesNotContain("0 | 120", read.Text);
        Assert.Contains("120", read.Text);
        Assert.Null(read.Reason);
    }

    [Fact]
    public void A_line_break_in_a_cell_is_no_letters()
    {
        var read = FileReaders.For("a.xlsx").Read(Edit(Workbook.Write(("표", [["학교@대표", "수"], ["소음@3회", "7"]])), sheet => sheet.Replace("@", "_x000D_\n", StringComparison.Ordinal)));

        Assert.Equal("소음 3회 | 7", read.Text[read.Blocks[^1].Start..read.Blocks[^1].End]);
        Assert.Contains("학교 대표", new Splitter(1000, null).Split(read)[^1].SearchText);
    }

    /// <summary>Japanese input stores how a cell is read aloud beside its text. The program shows it only when asked to.</summary>
    [Fact]
    public void How_a_cell_is_read_aloud_is_not_its_text()
    {
        var read = FileReaders.For("a.xlsx").Read(Edit(Workbook.Write(("표", [["操作", "数"], ["削除", "7"]])), sheet =>
        {
            Assert.Contains("削除</t>", sheet);
            return sheet.Replace("削除</t>", "削除</t><rPh sb=\"0\" eb=\"2\"><t>サクジョ</t></rPh>", StringComparison.Ordinal);
        }));

        Assert.Equal("削除 | 7", read.Text[read.Blocks[^1].Start..read.Blocks[^1].End]);
        Assert.DoesNotContain("サクジョ", read.Text);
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

    /// <summary>The workbook with the XML of a part changed, or added: its first sheet if none is named.</summary>
    internal static byte[] Edit(byte[] workbook, Func<string, string> change, string part = "xl/worksheets/sheet1.xml")
    {
        using var file = new MemoryStream();
        file.Write(workbook);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var xml = "";
            if (zip.GetEntry(part) is { } entry)
            {
                using (var reader = new StreamReader(entry.Open())) xml = reader.ReadToEnd();
                entry.Delete();
            }

            using var writer = new StreamWriter(zip.CreateEntry(part).Open());
            writer.Write(change(xml));
        }

        return file.ToArray();
    }

    private static Extraction Read(string[][] rows) => FileReaders.For("a.xlsx").Read(Workbook.Write(("표", rows)));

    private static IEnumerable<(int, int, PassageOrigin?, string, string?)> Places(Extraction read, int max) => new Splitter(max, null).Split(read).Select(p => (p.Start, p.End, p.Origin is { } o ? o with { CoveredCells = null } : null, string.Join(", ", p.Origin?.CoveredCells ?? []), p.SearchText));
}
