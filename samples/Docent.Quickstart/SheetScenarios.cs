using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>Excel workbooks.</summary>
internal sealed class SheetScenarios(Options options)
{
    private const string New = "valves-2026.xlsx", Old = "valves-2026.xls";

    public async Task Find()
    {
        Title("sheets — a workbook with a title, an empty row, merged cells, a comment, a sum and a hidden sheet");
        using var folder = SampleFolder.Empty();
        folder.CopyIn("sheets");
        File.Delete(folder.At(Old));
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var lists = await Fresh(docent, "lists");
        var synced = await lists.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        foreach (var change in synced.Changes) Show($"  {change}");
        Check("the hidden sheet was left out, and is named", synced.Changes[0].Document is { Reason: "partial", Detail: "1 hidden sheet was left out: 원가" });

        foreach (var (question, sheet, row, words) in new[]
                 {
                     ("V-13 다음 점검일은 언제인가요?", "점검표", 6, "V-13 | 9 | 66.0% | 2026-04-08 | 정비 2팀"),
                     ("V-34 다음 점검일은 언제인가요?", "점검표", 27, "V-34 | 12 | 99.0% | 2026-11-25 | 정비 2팀"),
                     ("PTFE 밸브 시트의 재고는 몇 개인가요?", "예비품", 4, "밸브 시트 | PTFE | 14 |"),
                 })
        {
            Say($"Ask «{question}»");
            var found = await lists.Documents.SearchAsync(question, top: 1);
            Show(found);
            var best = found.Passages[0];
            var (_, first, _, last) = Workbook.Range(best.Cells!);
            Check($"row {row} of the sheet {sheet} comes first", best.Sheet == sheet && first <= row && row <= last && best.Text.Contains(words, StringComparison.Ordinal));
            Check("the headers are beside the text and not in it", best.ColumnHeaders is { } headers && best.HeaderCells is not null && !best.Text.Contains(headers.Split(" | ")[0], StringComparison.Ordinal));
        }

        Say("Ask «핸들이 뻑뻑한 밸브는 무엇으로 관리하나요?»");
        var comment = (await lists.Documents.SearchAsync("핸들이 뻑뻑한 밸브는 무엇으로 관리하나요?", top: 1)).Passages[0];
        Show(comment);
        Check("the comment says which cell it is on", comment is { Part: PassagePart.Comment, Sheet: "점검표", Cells: "B6" });
        var all = (await lists.Documents.GetAsync(New))!;
        Check("no cell's text holds words of the comment", all.Passages.Where(p => p.Part == PassagePart.Body).All(p => !p.Text.Contains("윤활제", StringComparison.Ordinal)));
        Check("nothing of the hidden sheet is kept", !all.Text.Contains("외주", StringComparison.Ordinal) && !all.Text.Contains("7310000", StringComparison.Ordinal));

        Say("Store the same content as Excel 97 wrote it, and each of the two files under the ending of the other:");
        foreach (var (from, to) in new[] { (Old, Old), (Old, New), (New, Old) })
        {
            using var other = SampleFolder.Empty();
            File.Copy(Path.Combine(SampleFolder.Source, "sheets", from), other.At(to));
            var again = await Fresh(docent, "again");
            await again.Documents.SyncFolderAsync(other.Path);
            var document = (await again.Documents.GetAsync(to))!;
            Check($"the content of {from} as {to}: the same {document.Passages.Count} passages in the same cells", document.Passages.Select(Facts).SequenceEqual(all.Passages.Select(Facts)) && document.Info.Detail == all.Info.Detail);
        }

        static (string, string, string?, string?) Facts(Passage p) => (p.Text, p.Place, p.ColumnHeaders, p.HeaderCells);
    }

    public async Task Large()
    {
        Title("sheets-large — thousands of rows, and hundreds of columns");
        string[] places = ["1공장", "2공장", "창고", "옥상"], states = ["정상", "교체 필요", "점검 중"];
        var workbook = Workbook.Write(
            ("계측기", Enumerable.Range(0, 5001).Select(i => i == 0 ? ["번호", "계측기", "위치", "상태", "측정값", "비고"]
                : new[] { $"{i}", $"G-{10000 + i}", places[i * 7 % 4], states[i * 5 % 3], $"{i * 37 % 1000 / 10.0:0.0}", i % 9 == 0 ? "표시가 흐려 다시 읽는다" : "" })),
            ("시간별", Enumerable.Range(0, 41).Select(r => Enumerable.Range(0, 200).Select(c => r == 0 ? c == 0 ? "설비" : $"{c}회" : c == 0 ? $"설비 {r}" : $"{r * 1000 + c}").ToArray())));
        using var folder = SampleFolder.Empty();
        await File.WriteAllBytesAsync(folder.At("gauges.xlsx"), workbook);
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var lists = await Fresh(docent, "lists");

        Say("Sync a workbook with a sheet of 5,001 rows and one of 200 columns:");
        Show(await lists.Documents.SyncFolderAsync(folder.Path));
        var document = (await lists.Documents.GetAsync("gauges.xlsx"))!;

        Say("Open the workbook without docent, and compare each passage with the cells it names:");
        var cells = Workbook.Read(workbook);
        var sheets = new Dictionary<string, int> { ["계측기"] = 1, ["시간별"] = 2 };
        var (wrong, cutRows) = (0, 0);
        var seen = new HashSet<(int, int, int)>();
        foreach (var passage in document.Passages)
        {
            var sheet = sheets[passage.Sheet!];
            var (firstColumn, firstRow, lastColumn, lastRow) = Workbook.Range(passage.Cells!);
            var there = (from row in Enumerable.Range(firstRow, lastRow - firstRow + 1) from column in Enumerable.Range(firstColumn, lastColumn - firstColumn + 1) where cells.ContainsKey((sheet, row, column)) select (sheet, row, column)).ToList();
            var said = passage.Text.Split(['|', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!said.SequenceEqual(there.Select(c => cells[c]))) wrong++;
            if (lastRow > firstRow && Enumerable.Range(firstRow, lastRow - firstRow + 1).Any(row => cells.Keys.Count(c => c.Sheet == sheet && c.Row == row) != there.Count(c => c.row == row))) cutRows++;
            seen.UnionWith(there);
        }

        Show($"{document.Passages.Count} passages · {wrong} whose cells hold something else · {cells.Count - seen.Count} of {cells.Count} values in no passage");
        Check("every passage is what its cells hold", wrong == 0);
        Check("every value is in a passage", seen.Count == cells.Count);
        Check("passages end where rows end; only a row too long for one passage is cut, and then no other is with it", cutRows == 0);
        if (lists.Documents.MaxPassageTokens is { } limit)
        {
            Show($"longest {document.Passages.Max(p => p.Tokens ?? 0)} tokens · the model takes {limit}");
            Check("none is longer than the model takes", document.Passages.All(p => p.Tokens is > 0 && p.Tokens <= limit));
        }

        Say("Ask «G-14321 계측기의 상태는 어떤가요?»");
        var found = await lists.Documents.SearchAsync("G-14321 계측기의 상태는 어떤가요?", top: 1);
        Show(found);
        Check("the row comes first", found.Passages[0].Text.Contains("G-14321", StringComparison.Ordinal));

        Say("Count and average rows, which no passage can answer, and compare with the values put in:");
        foreach (var table in (await lists.Documents.ListTablesAsync("gauges.xlsx")).Tables) Show($"{table.Name}: {table.RowCount} rows · {string.Join(", ", table.Columns.Take(6).Select(c => c.Name))}{(table.Columns.Count > 6 ? ", …" : "")}");
        var answer = await lists.Documents.QueryTablesAsync("gauges.xlsx", "SELECT count(*), round(avg(\"측정값\"), 4) FROM \"계측기\" WHERE \"위치\" = '창고' AND \"상태\" = '교체 필요'");
        var expected = Enumerable.Range(1, 5000).Where(i => places[i * 7 % 4] == "창고" && states[i * 5 % 3] == "교체 필요").ToList();
        Show($"{string.Join(" · ", answer.Rows[0])}\nmade from: {string.Join(", ", answer.MadeFrom[0].Columns.Select(c => $"{c.Name} ({c.Letter})"))} · {answer.MadeFrom[0].RowCount} rows");
        Check("the count and the average are right", answer.Rows[0][0] == $"{expected.Count}" && Math.Abs(double.Parse(answer.Rows[0][1]!, System.Globalization.CultureInfo.InvariantCulture) - expected.Average(i => i * 37 % 1000 / 10.0)) < 0.001);
        Check("the answer names the rows it was made from", answer.MadeFrom[0].Rows!.SelectMany(r => Enumerable.Range(r.From, r.To - r.From + 1)).SequenceEqual(expected.Select(i => i + 1)));
    }

    private static async Task<DocentCollection> Fresh(DocentClient docent, string name)
    {
        if ((await docent.Collections.ListAsync()).Any(c => c.Name == name)) await docent.Collections.DeleteAsync(name, confirm: name);
        return await docent.Collections.EnsureAsync(name);
    }
}
