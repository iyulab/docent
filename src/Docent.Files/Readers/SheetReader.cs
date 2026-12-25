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

    private sealed record Row(int Number, IReadOnlyList<Cell> Cells);

    private readonly record struct Cell(int Column, string Text, string? Comment, int LastColumn, int LastRow);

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
            foreach (var section in json.RootElement.Each("sections"))
            {
                var name = (section.Word("name") ?? "").ReplaceLineEndings(" ").Trim();
                if (section.Word("visibility") is { } visibility && visibility != "visible")
                {
                    hidden.Add(name);
                    continue;
                }

                var rows = section.Each("content").Where(b => b.Word("type") == "Table").SelectMany(t => Lay(t.Each("rows"))).ToList();
                var (from, to) = Headers(rows);
                sheets.Add(new Sheet(name, from, to, Above(rows, from, to)));

                // An empty cell keeps its place, or the values after it would stand under the wrong header. Columns nobody uses have none.
                var columns = rows.SelectMany(r => r.Cells).Where(c => c.Text.Length > 0).Select(c => c.Column).Distinct().Order().ToArray();
                foreach (var row in rows)
                {
                    var filled = row.Cells.Where(c => c.Text.Length > 0).ToDictionary(c => c.Column);
                    if (filled.Count == 0) continue;
                    var last = filled.Keys.Max();
                    builder.AddRow(sheets.Count - 1, row.Number, [.. columns.TakeWhile(c => c <= last).Select(c => filled.TryGetValue(c, out var cell) ? (c, cell.Text, cell.LastColumn, cell.LastRow) : (c, "", c, row.Number))]);
                }

                foreach (var row in rows)
                    foreach (var cell in row.Cells.Where(c => c.Comment is not null)) builder.AddRow(sheets.Count - 1, row.Number, [(cell.Column, "", cell.LastColumn, cell.LastRow)], cell.Comment);
            }

            var detail = hidden.Count == 0 ? null : $"{hidden.Count} hidden {(hidden.Count == 1 ? "sheet was" : "sheets were")} left out: {string.Join(", ", hidden)}";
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

    /// <summary>The rows with each cell in its column. The file leaves out what a merged cell covers, and rows without content.</summary>
    private static List<Row> Lay(IEnumerable<JsonElement> rows)
    {
        var laid = new List<Row>();
        var covered = new Dictionary<int, int>(); // for each column, the last row a cell above reaches into
        var before = 0;
        foreach (var row in rows)
        {
            var number = (int)row.Number("sheet_row");
            if (number <= before) number = before + 1;
            before = number;
            var cells = new List<Cell>();
            var column = 1;
            foreach (var cell in row.Each("cells"))
            {
                while (covered.GetValueOrDefault(column) >= number) column++;
                var (last, bottom) = (column + Math.Max((int)cell.Number("col_span"), 1) - 1, number + Math.Max((int)cell.Number("row_span"), 1) - 1);
                var text = string.Join(' ', cell.Each("content").Select(Words).Where(w => w.Length > 0));
                var comment = cell.Word("comment")?.Trim();
                if (text.Length > 0 || comment is { Length: > 0 }) cells.Add(new Cell(column, text, comment is { Length: > 0 } ? comment : null, last, bottom));
                if (bottom > number)
                    for (var c = column; c <= last && c - column < 1_000; c++) covered[c] = bottom;
                column = last + 1;
            }

            if (cells.Count > 0) laid.Add(new Row(number, cells));
        }

        return laid;
    }

    /// <summary>
    /// The first row that is about as full as the rows of this sheet usually are and holds words only. Where its cells reach down into
    /// the rows below, those are headers as well. A sheet without such a row has none: a guess would be searched with every passage.
    /// </summary>
    private static (int From, int To) Headers(List<Row> rows)
    {
        var filled = rows.Select(r => r.Cells.Count(c => c.Text.Length > 0)).ToList();
        if (filled.Count < 2) return default;
        var sizes = filled.Take(UsualOf).Order().ToList();
        var least = Math.Max(2, 0.75 * sizes[sizes.Count / 2]);
        for (var i = 0; i < Math.Min(rows.Count - 1, HeaderWithin); i++)
        {
            if (filled[i] < least || !IsWords(rows[i])) continue;

            // Headers are as full as what they head. When a row of words below is much fuller, this one is a title.
            if (Enumerable.Range(i + 1, Math.Max(0, Math.Min(rows.Count - 1, HeaderWithin) - i - 1)).Any(j => filled[j] >= 1.5 * filled[i] && IsWords(rows[j]))) continue;
            var to = rows[i].Cells.Max(c => c.LastRow);
            var last = i;
            while (last + 1 < rows.Count - 1 && rows[last + 1].Number <= to && last - i < 4 && IsWords(rows[last + 1])) last++;
            return (rows[i].Number, rows[last].Number);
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
