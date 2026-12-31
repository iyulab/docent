using System.Text.RegularExpressions;
using Docent.Core;
using Docent.Quickstart;
using Docent.Readers;
using Docent.Storage;
using Xunit;

namespace Docent.Tests;

/// <summary>The tables of a workbook as data, and what a query over them may do and says.</summary>
public sealed class TableTests
{
    private static readonly string[][] Orders =
    [
        ["지역", "주문일", "수량", "비고"], ["북", "2026-01-03", "10", "0012"], ["남", "2026-01-04", "25", "0100"], ["북", "2026-02-01", "7", ""], ["동", "2026-02-02", "3.5", "0007"],
    ];

    private static CancellationToken Now => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_answer_says_the_columns_and_rows_it_was_made_from()
    {
        foreach (var (sql, answer, columns, rows) in new (string, string, string, string?)[]
                 {
                     ("SELECT count(*) FROM 주문 WHERE 지역 = '북'", "2", "지역", "2,4"),
                     ("SELECT sum(\"수량\") AS n FROM \"주문\" AS o WHERE o.\"지역\" = '북' GROUP BY 지역 ORDER BY n LIMIT 1;", "17", "지역,수량", "2,4"),
                     ("select 지역 from 주문 -- where\nwhere 수량 > (select avg(수량) from 주문) order by 수량 desc", "남", "지역,수량", "3"),
                     ("SELECT 비고 FROM 주문 WHERE 비고 = '0012'", "0012", "비고", "2"),
                     ("SELECT avg(수량) FROM 주문 WHERE 주문일 LIKE '2026-02%'", "5.25", "주문일,수량", "4,5"),
                     ("SELECT count(*) FROM 주문 WHERE 지역 = 'WHERE'", "0", "지역", ""),
                     ("SELECT row_number FROM 주문 WHERE 비고 IS NULL", "4", "비고", "4"),
                     ("WITH x AS (SELECT 수량 FROM 주문) SELECT max(수량) FROM x", "25", "수량", null),
                     ("SELECT max(a.수량) FROM 주문 a JOIN 주문 b ON a.지역 = b.지역", "25", "지역,수량", null),
                     ("SELECT 수량 FROM 주문 WHERE 지역 = '동' UNION SELECT 수량 FROM 주문 WHERE 지역 = '남'", "3.5;25", "지역,수량", null),
                 })
        {
            var found = await AskAsync(Orders, sql);
            Assert.Equal(answer, string.Join(';', found.Rows.Select(r => r[0])));
            var used = Assert.Single(found.Used);
            Assert.Equal(columns, string.Join(',', used.Columns.Select(c => c.Name)));
            Assert.Equal(rows, used.Rows is null ? null : string.Join(',', used.Rows));
        }
    }

    [Theory]
    [InlineData("SELECT sum(\"무게\") FROM 주문", "invalid_sql", "no such column: \"무게\"")]
    [InlineData("SELECT 수량 FROM 주문 WHERE \"북\" = 지역", "invalid_sql", "no such column")]
    [InlineData("SELECT * FROM 없음", "invalid_sql", "no such table")]
    [InlineData("SELECT sum(지역) FROM 주문", "invalid_sql", "sum() met words among the numbers")]
    [InlineData("SELECT sum(수량) OVER () FROM 주문", "invalid_sql", "may not be used as a window function")]
    [InlineData("SELECT 1; SELECT 2", "only_select", "one SELECT")]
    [InlineData("SELECT 1; DROP TABLE 주문", "only_select", "")]
    [InlineData("-- nothing", "only_select", "")]
    [InlineData("DELETE FROM 주문", "only_select", "")]
    [InlineData("INSERT INTO 주문 SELECT * FROM 주문", "only_select", "")]
    [InlineData("CREATE TEMP TABLE t AS SELECT 1", "only_select", "")]
    [InlineData("ATTACH DATABASE '/tmp/docent-attached.db' AS x", "only_select", "")]
    [InlineData("VACUUM INTO '/tmp/docent-attached.db'", "only_select", "")]
    [InlineData("PRAGMA temp_store_directory = '/tmp'", "only_select", "")]
    [InlineData("SELECT * FROM pragma_database_list", "only_select", "")]
    [InlineData("SELECT load_extension('x')", "", "")]
    [InlineData("SELECT readfile('/etc/hosts')", "invalid_sql", "no such function")]
    public async Task Only_what_reads_the_tables_is_answered_and_nothing_unknown_is_taken_for_a_value(string sql, string rule, string says)
    {
        var refused = await Assert.ThrowsAsync<QueryException>(() => AskAsync(Orders, sql));

        if (rule.Length > 0) Assert.Equal(rule, refused.Rule);
        Assert.Contains(says, refused.Message);
        Assert.False(File.Exists("/tmp/docent-attached.db"));
    }

    [Theory]
    [InlineData("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n", "too_slow")]
    [InlineData("WITH RECURSIVE n(i, x) AS (SELECT 1, hex(zeroblob(400000)) UNION ALL SELECT i + 1, x || '' FROM n) SELECT count(*) FROM (SELECT x FROM n ORDER BY x || i)", "too_large too_slow")]
    public async Task A_query_that_does_not_end_is_stopped(string sql, string rules)
    {
        var refused = await Assert.ThrowsAsync<QueryException>(() => TableQuery.RunAsync(Tables(Orders), sql, TimeSpan.FromSeconds(1), Now));

        Assert.Contains(refused.Rule, rules);
    }

    [Fact]
    public async Task What_the_caller_gives_up_is_given_up()
    {
        using var cancel = new CancellationTokenSource(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TableQuery.RunAsync(Tables(Orders), "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n", TimeSpan.FromMinutes(1), cancel.Token));
    }

    [Fact]
    public async Task Long_answers_are_cut_and_say_so()
    {
        string[][] rows = [["번호", "값"], .. Enumerable.Range(1, 250).Select(i => new[] { $"n{i}", $"{i}" })];

        var cut = await AskAsync(rows, "SELECT * FROM 주문");
        Assert.Equal((TableQuery.MostRows, true), (cut.Rows.Count, cut.IsMore));
        Assert.Equal(250, cut.Used[0].Rows!.Count);
        Assert.False((await AskAsync(rows, "SELECT * FROM 주문 LIMIT 100")).IsMore);
        Assert.Equal("31375", (await AskAsync(rows, "SELECT sum(값) FROM 주문")).Rows[0][0]);
    }

    [Fact]
    public async Task Totals_among_the_rows_are_named_when_they_were_counted()
    {
        string[][] rows = [["품목", "값"], ["가", "1"], ["소 계", "1"], ["나", "2"], ["합계", "3"]];

        Assert.Equal([3, 5], (await AskAsync(rows, "SELECT sum(값) FROM 주문")).TotalRows);
        Assert.Empty((await AskAsync(rows, "SELECT sum(값) FROM 주문 WHERE 품목 NOT IN ('소 계', '합계')")).TotalRows);
        Assert.Empty((await AskAsync(rows, "SELECT * FROM 주문")).TotalRows);
    }

    [Fact]
    public void Columns_have_names_of_their_own_and_codes_stay_words()
    {
        var table = Assert.Single(Tables([["값", "값", "row_number", "코드"], ["1", "2", "3", "0012"], ["4", "5,000", "6", "17"], ["없음", "7", "8", "18"], ["9", "8", "9", "19"]]));

        Assert.Equal(["값", "값 (B)", "row_number (C)", "코드"], table.Columns.Select(c => c.Name));
        Assert.Equal([TableColumnKind.Mixed, TableColumnKind.Number, TableColumnKind.Number, TableColumnKind.Text], Enumerable.Range(0, 4).Select(i => table.KindOf(i)));
        Assert.Equal(5000, table.Rows[1].Cells[1]!.Value);
        Assert.Equal([2, 3, 4, 5], table.Rows.Select(r => r.Row));
    }

    [Fact]
    public async Task Names_and_values_are_asked_with_the_spaces_that_can_be_seen()
    {
        var found = await AskAsync([["설  치  위  치", "수 량"], ["지상\u00a0 2층", "2"], ["지상 2층", "3"], ["승강장", "4"]], "SELECT sum(\"수 량\") FROM 주문 WHERE \"설 치 위 치\" = '지상 2층'");

        Assert.Equal("5", found.Rows[0][0]);
    }

    [Fact]
    public async Task A_sheet_without_headers_is_asked_by_the_letters()
    {
        var found = await AskAsync([["1", "2"], ["3", "4"], ["5", "6"]], "SELECT sum(\"column B\") FROM 주문");

        Assert.Equal("12", found.Rows[0][0]);
        Assert.Equal([1, 2, 3], found.Used[0].Rows);
    }

    [Fact]
    public async Task Numbers_are_those_of_the_file_where_the_sheet_shows_them_rounded()
    {
        // A rate of 0.66 is shown as 66.0%, and a date is a number in the file, and is asked as it is shown.
        var tables = DataTable.Of(FileReaders.For("a.xlsx").Read(await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Root, "sheets", "valves-2026.xlsx"), Now)));
        var cells = tables.SelectMany(t => t.Rows.SelectMany(r => r.Cells)).OfType<DataCell>().ToList();

        Assert.All(cells.Where(c => c.Text.EndsWith('%')), c => Assert.InRange(c.Number!.Value, 0, 1));
        Assert.Contains(cells, c => c.Text.EndsWith('%'));
        Assert.All(cells.Where(c => c.Text.StartsWith("2026-", StringComparison.Ordinal)), c => Assert.Null(c.Value));
        Assert.Contains(cells, c => c.Text.StartsWith("2026-", StringComparison.Ordinal));
    }

    [Fact]
    public void Words_of_a_merged_cell_hold_in_every_row_and_a_number_counts_once()
    {
        var workbook = SheetReaderTests.Edit(Workbook.Write(("표", [["팀", "예산", "이름"], ["정비", "500", "김"], ["", "", "이"], ["", "", "박"], ["전산", "300", "최"]])),
            sheet => sheet.Replace("</sheetData>", "</sheetData><mergeCells count=\"2\"><mergeCell ref=\"A2:A4\"/><mergeCell ref=\"B2:B4\"/></mergeCells>", StringComparison.Ordinal));
        var table = Assert.Single(DataTable.Of(FileReaders.For("a.xlsx").Read(workbook)));

        Assert.Equal(["정비", "정비", "정비", "전산"], table.Rows.Select(r => r.Cells[0]?.Text));
        Assert.Equal(["500", null, null, "300"], table.Rows.Select(r => r.Cells[1]?.Text));
    }

    [Fact]
    public void Other_documents_have_no_tables() => Assert.Empty(DataTable.Of(FileReaders.For("a.md").Read("| a | b |\n|---|---|\n| 1 | 2 |"u8.ToArray())));

    private static IReadOnlyList<DataTable> Tables(string[][] rows) => DataTable.Of(FileReaders.For("a.xlsx").Read(SheetReaderTests.Edit(Workbook.Write(("주문", rows)), AsWords)));

    /// <summary>Codes such as 0012 are words in a workbook; written as numbers they would lose their zeros.</summary>
    private static string AsWords(string sheet) => Regex.Replace(sheet, "<c (r=\"[A-Z]+[0-9]+\")><v>(0[0-9]+)</v></c>", "<c $1 t=\"inlineStr\"><is><t>$2</t></is></c>");

    private static Task<QueryAnswer> AskAsync(string[][] rows, string sql) => TableQuery.RunAsync(Tables(rows), sql, TimeSpan.FromSeconds(30), Now);
}
