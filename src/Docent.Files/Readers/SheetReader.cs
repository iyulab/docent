using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docent.Core;
using Undoc;

namespace Docent.Readers;

/// <summary>Excel workbooks, new (XLSX, XLSM) and old (XLS). The content decides which it is, not the name.</summary>
internal static partial class SheetReader
{
    /// <summary>The headers are looked for in so many rows from the top, and what is usual is taken from so many.</summary>
    private const int HeaderWithin = 15, UsualOf = 400;

    private sealed record Row(int Number, IReadOnlyList<Cell> Cells, bool IsHidden = false, int Uncalculated = 0, int Unshown = 0);

    private readonly record struct Cell(int Column, string Text, string? Comment, int LastColumn, int LastRow, double? Number);

    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UndocDocument.ParseBytes(content);
            using var json = Json.Parse(document.ToJson(false));
            if (json.RootElement.Word("format")?.StartsWith("xls", StringComparison.Ordinal) != true) return Extraction.Unreadable(DocumentReason.Damaged, "it is not an Excel workbook, whatever its name says");
            var builder = new ExtractionBuilder();
            var sheets = new List<Sheet>();
            var hidden = new List<string>();
            var others = new List<string>();
            var (uncalculated, unshown) = (0, 0);
            foreach (var section in json.RootElement.Each("sections"))
            {
                var name = (section.Word("name") ?? "").ReplaceLineEndings(" ").Trim();
                if (section.Word("visibility") is { } visibility && visibility != "visible")
                {
                    hidden.Add(name);
                    continue;
                }

                var tables = section.Each("content").Where(b => b.Word("type") == "Table").ToList();
                var unseen = tables.SelectMany(t => t.Each("hidden_columns")).Select(c => c.GetInt32()).ToHashSet();
                var all = tables.SelectMany(t => Lay(t.Each("rows"))).ToList();
                var (hiddenRows, hiddenColumns) = (all.Count(r => r.IsHidden && r.Cells.Count > 0), unseen.Count(c => all.Exists(r => r.Cells.Any(x => x.Column == c))));
                if (hiddenRows + hiddenColumns > 0) others.Add($"{Counted(hiddenRows, hiddenColumns)} of the sheet {name} {(hiddenRows + hiddenColumns == 1 ? "is hidden and was" : "are hidden and were")} left out");
                uncalculated += all.Sum(r => r.Uncalculated);
                unshown += all.Where(r => !r.IsHidden).Sum(r => r.Unshown);
                var rows = all.Where(r => !r.IsHidden).Select(r => r with { Cells = [.. r.Cells.Where(c => !unseen.Contains(c.Column))] }).Where(r => r.Cells.Count > 0).ToList();

                // An empty cell keeps its place, or the values after it would stand under the wrong header. Columns nobody uses have none.
                var columns = rows.SelectMany(r => r.Cells).Where(c => c.Text.Length > 0).Select(c => c.Column).Distinct().Order().ToArray();
                var covered = Covered(rows, columns);
                foreach (var (table, (above, to)) in Tables(rows, [.. all.Where(r => r.IsHidden).Select(r => r.Number)]))
                {
                    var from = above?.Number ?? 0;
                    sheets.Add(new Sheet(name, from, to, Above(table, from, to)));
                    foreach (var row in table)
                    {
                        var filled = row.Cells.Where(c => c.Text.Length > 0).ToDictionary(c => c.Column);
                        if (filled.Count == 0) continue;
                        var last = filled.Keys.Max();
                        builder.AddRow(sheets.Count - 1, row.Number, [.. columns.TakeWhile(c => c <= last).Select(c => filled.TryGetValue(c, out var cell) ? (c, cell.Text, cell.LastColumn, cell.LastRow, cell.Number) : (c, "", c, row.Number, null))], covered: covered.GetValueOrDefault(row.Number));
                    }

                    foreach (var row in table)
                        foreach (var cell in row.Cells.Where(c => c.Comment is not null)) builder.AddRow(sheets.Count - 1, row.Number, [(cell.Column, "", cell.LastColumn, cell.LastRow, null)], cell.Comment);
                }
            }

            if (hidden.Count > 0) others.Insert(0, $"{hidden.Count} hidden {(hidden.Count == 1 ? "sheet was" : "sheets were")} left out: {string.Join(", ", hidden)}");
            if (uncalculated > 0) others.Add($"{uncalculated} {(uncalculated == 1 ? "formula has" : "formulas have")} no result in the file, since no program calculated {(uncalculated == 1 ? "it" : "them")}");
            if (unshown > 0) others.Add($"{unshown} {(unshown == 1 ? "cell has" : "cells have")} a format that shows nothing and {(unshown == 1 ? "was" : "were")} left out");
            var detail = others.Count == 0 ? null : string.Join("; ", others);
            var read = detail is null ? builder.Build() : builder.Count == 0 ? Extraction.Unreadable(DocumentReason.NoText, $"it holds no other text: {detail}") : builder.Build(DocumentReason.Partial, detail);
            return read with { Sheets = sheets };
        }
        catch (UndocException e)
        {
            return e.Kind == UndocErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as an Excel workbook");
        }
    }

    /// <summary>The rows that hold something, with each cell in its column.</summary>
    private static List<Row> Lay(IEnumerable<JsonElement> rows)
    {
        var laid = new List<Row>();
        foreach (var row in rows)
        {
            var number = (int)row.Number("sheet_row");
            var cells = new List<Cell>();
            var (uncalculated, unshown) = (0, 0);
            foreach (var cell in row.Each("cells"))
            {
                var column = (int)cell.Number("sheet_column");

                // What the format shows, where that is not what the cell holds: 86.9% for 0.8692. It can be nothing at all, as it often is for a zero.
                var shown = cell.Word("displayed")?.Trim();
                var text = shown ?? string.Join(' ', cell.Each("content").Select(Words).Where(w => w.Length > 0));
                if (shown is "" && !(cell.Part("number") is not null && cell.Number("number") == 0)) unshown++;
                var comment = cell.Word("comment")?.Trim();
                if (cell.Is("uncalculated")) uncalculated++;
                if (text.Length > 0 || comment is { Length: > 0 }) cells.Add(new Cell(column, text, comment is { Length: > 0 } ? comment : null, column + Math.Max((int)cell.Number("col_span"), 1) - 1, Math.Max((int)cell.Number("sheet_last_row"), number), cell.Part("number") is null ? null : cell.Number("number")));
            }

            // What a filter hides for now is in the list all the same.
            if (cells.Count + uncalculated + unshown > 0) laid.Add(new Row(number, cells, row.Word("visibility") == "hidden", uncalculated, unshown));
        }

        return laid;
    }

    /// <summary>For each row by its number, which of the columns a merged cell covers there, and what it says.</summary>
    private static Dictionary<int, List<(int Place, int Column, string Text, bool IsFromAbove)>> Covered(List<Row> rows, int[] columns)
    {
        var covered = new Dictionary<int, List<(int Place, int Column, string Text, bool IsFromAbove)>>();
        var reaching = new (int Row, int LastRow, string Text)[columns.Length];
        foreach (var row in rows)
        {
            foreach (var cell in row.Cells.Where(c => c.Text.Length > 0 && (c.LastColumn > c.Column || c.LastRow > row.Number)))
            {
                var place = Array.BinarySearch(columns, cell.Column);
                for (var i = place + 1; i < columns.Length && columns[i] <= cell.LastColumn; i++) reaching[i] = (row.Number, cell.LastRow, cell.Text);
                reaching[place] = (row.Number, cell.LastRow, cell.Text);
            }

            var own = row.Cells.Where(c => c.Text.Length > 0).Select(c => c.Column).ToHashSet();
            for (var i = 0; i < columns.Length; i++)
            {
                if (reaching[i].LastRow < row.Number || own.Contains(columns[i])) continue;
                if (!covered.TryGetValue(row.Number, out var places)) covered[row.Number] = places = [];
                places.Add((i, columns[i], reaching[i].Text, reaching[i].Row < row.Number));
            }
        }

        return covered;
    }

    private static string Counted(int rows, int columns) => string.Join(" and ", new[] { (rows, "row"), (columns, "column") }.Where(c => c.Item1 > 0).Select(c => $"{c.Item1} {c.Item2}{(c.Item1 == 1 ? "" : "s")}"));

    /// <summary>
    /// The tables of a sheet, one below the other, each with its headers. After empty rows another table begins when it brings a title
    /// or headers of its own. Otherwise the rows go on under the headers there are.
    /// </summary>
    private static List<(List<Row> Rows, (Row? From, int To) Headers)> Tables(List<Row> rows, HashSet<int> hidden)
    {
        var tables = new List<(List<Row> Rows, (Row? From, int To) Headers)>();
        for (var i = 0; i < rows.Count;)
        {
            var next = i + 1;
            while (next < rows.Count && Follows(rows[next - 1], rows[next].Number)) next++;
            var part = rows[i..next];
            i = next;
            if (tables.Count == 0 || tables[^1].Headers.From is null && !IsTitle(part[0]))
            {
                // A title can stand apart from its table.
                if (tables.Count > 0) tables[^1].Rows.AddRange(part);
                else tables.Add((part, default));
                tables[^1] = (tables[^1].Rows, Headers(tables[^1].Rows));
                continue;
            }

            var own = Headers(part);
            if (IsTitle(part[0]) || (own.From is { } above && HasFiguresBelow(part, above, own.To))) tables.Add((part, own));
            else tables[^1].Rows.AddRange(part);
        }

        return tables;

        // Whether no empty row lies between.
        bool Follows(Row row, int number)
        {
            var end = Math.Max(row.Number, row.Cells.Max(c => c.LastRow)) + 1;
            while (end < number && hidden.Contains(end)) end++;
            return number <= end;
        }

        static bool IsTitle(Row row) => row.Cells.Count(c => c.Text.Length > 0) == 1 && IsWords(row);

        // Words above figures: the row says what the figures are.
        static bool HasFiguresBelow(List<Row> rows, Row above, int to)
        {
            var below = rows.Where(r => r.Number > to).ToList();
            return above.Cells.Any(h => below.Count(r => r.Cells.Any(c => c.Column == h.Column && Figures().IsMatch(c.Text))) * 2 > below.Count);
        }
    }

    /// <summary>
    /// The first row that is about as full as the rows of this table usually are and holds words only. Where its cells reach down into
    /// the rows below, or over several columns that have words of their own below, those are headers as well. A table without such a row
    /// has none: a guess would be searched with every passage.
    /// </summary>
    private static (Row? From, int To) Headers(List<Row> rows)
    {
        var filled = rows.Select(r => r.Cells.Count(c => c.Text.Length > 0)).ToList();
        if (filled.Count < 2) return default;

        // Two headers over two columns each fill four, but one cell over all columns is a title.
        var wide = rows.Select((r, i) => filled[i] < 2 ? filled[i] : r.Cells.Where(c => c.Text.Length > 0).Sum(c => c.LastColumn - c.Column + 1)).ToList();
        var sizes = filled.Take(UsualOf).Order().ToList();
        var least = Math.Max(2, 0.75 * sizes[sizes.Count / 2]);
        for (var i = 0; i < Math.Min(rows.Count - 1, HeaderWithin); i++)
        {
            if (wide[i] < least || !IsWords(rows[i])) continue;

            // Headers are as full as what they head. When a row of words below is much fuller, this one is a title.
            if (Enumerable.Range(i + 1, Math.Max(0, Math.Min(rows.Count - 1, HeaderWithin) - i - 1)).Any(j => filled[j] >= 1.5 * wide[i] && IsWords(rows[j]))) continue;
            var to = rows[i].Cells.Max(c => c.LastRow);
            if (rows[i].Cells.Any(c => c.Text.Length > 0 && c.LastColumn > c.Column)) to = Math.Max(to, rows[i].Number + 1);
            var last = i;
            while (last + 1 < rows.Count - 1 && rows[last + 1].Number <= to && last - i < 4 && IsWords(rows[last + 1])) last++;
            return (rows[i], rows[last].Number);
        }

        return default;
    }

    private static bool IsWords(Row row) => !row.Cells.Any(c => c.Text.Length > 0 && Figures().IsMatch(c.Text));

    /// <summary>What stands above each column, from the top down.</summary>
    private static List<ColumnHeader> Above(List<Row> rows, int from, int to)
    {
        var words = new SortedDictionary<int, List<string>>();
        foreach (var row in rows.Where(r => from > 0 && r.Number >= from && r.Number <= to))
        {
            foreach (var cell in row.Cells.Where(c => c.Text.Length > 0))
            {
                // A header over several columns is said once, unless each of them has one of its own below.
                for (var column = cell.Column; column <= (to > from ? Math.Min(cell.LastColumn, cell.Column + 200) : cell.Column); column++)
                {
                    if (!words.TryGetValue(column, out var above)) words[column] = above = [];
                    above.Add(cell.Text);
                }
            }
        }

        return [.. words.Select(w => new ColumnHeader(w.Key, string.Join(' ', w.Value)))];
    }

    private static string Words(JsonElement paragraph)
    {
        var text = new StringBuilder();
        foreach (var run in paragraph.Each("runs"))
        {
            text.Append(run.Word("text"));
            if (run.Is("line_break")) text.Append(' ');
        }

        return text.ToString().ReplaceLineEndings(" ").Trim();
    }

    [GeneratedRegex(@"^[\d,.\-:/%₩$€ ]+$")]
    private static partial Regex Figures();
}
