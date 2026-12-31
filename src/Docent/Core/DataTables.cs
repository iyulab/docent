using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Docent.Core;

/// <summary>A cell as data.</summary>
/// <param name="Text">What the sheet shows.</param>
/// <param name="Number">The number behind it, where the sheet shows one; it can have more digits than are shown.</param>
[JsonConverter(typeof(DataCellConverter))]
internal sealed record DataCell(string Text, double? Number = null)
{
    /// <summary>The cell as a number, when it is one.</summary>
    public double? Value => Number ?? DataTable.AsShown(Text);
}

/// <summary>A column of a table.</summary>
/// <param name="Name">What stands above it, or its letter. No two of a table have the same.</param>
/// <param name="Column">Its number in the sheet, from 1.</param>
internal sealed record DataColumn(string Name, int Column);

/// <summary>A row of a table.</summary>
/// <param name="Row">Its number as the sheet shows it.</param>
/// <param name="Cells">A cell for each column; null where it is empty.</param>
internal sealed record DataRow(int Row, IReadOnlyList<DataCell?> Cells);

/// <summary>A table of a workbook, to be asked as data: its rows below the headers.</summary>
/// <param name="Name">The name of its sheet, with a number when there are several tables in it.</param>
/// <param name="Sheet">The name of its sheet.</param>
/// <param name="Columns">Its columns, in the order of the sheet.</param>
/// <param name="Rows">Its rows that hold something.</param>
/// <param name="ColumnsLeftOut">How many columns more it has than are kept.</param>
internal sealed partial record DataTable(string Name, string Sheet, IReadOnlyList<DataColumn> Columns, IReadOnlyList<DataRow> Rows, int ColumnsLeftOut = 0)
{
    /// <summary>The column that holds the number of the row in the sheet.</summary>
    public const string RowNumber = "row_number";

    /// <summary>A database takes no more than 2,000.</summary>
    private const int MostColumns = 1000;

    /// <summary>What the cells of a column are. One code such as 0012 makes all of them words.</summary>
    /// <param name="place">Its place among the columns.</param>
    public ColumnKind KindOf(int place)
    {
        var (numbers, words, isCode) = (0, 0, false);
        foreach (var row in Rows)
        {
            if (row.Cells[place] is not { } cell) continue;
            if (cell.Value is not null) numbers++;
            else
            {
                words++;
                isCode |= double.TryParse(cell.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            }
        }

        return numbers == 0 || isCode || words > numbers ? ColumnKind.Text : words == 0 ? ColumnKind.Number : ColumnKind.Mixed;
    }

    /// <summary>The tables of a workbook; none for other documents.</summary>
    public static IReadOnlyList<DataTable> Of(Extraction extraction)
    {
        if (extraction.Sheets is not { } sheets) return [];
        var rows = new List<Block>[sheets.Count];
        foreach (var block in extraction.Blocks)
            if (block.Row is { IsComment: false } row && row.Row > sheets[row.Sheet].HeaderTo) (rows[row.Sheet] ??= []).Add(block);

        var tables = new List<DataTable>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < sheets.Count; i++)
            if (rows[i] is { } own) tables.Add(Of(extraction.Text, Unique(names, Speakable(Tidy(sheets[i].Name)), " (2)", n => $" ({n})"), sheets[i], own));
        return tables;
    }

    private static DataTable Of(string text, string name, Sheet sheet, List<Block> rows)
    {
        var numbers = rows.SelectMany(b => b.Row!.Cells.Select(c => c.Column)).Concat(sheet.Headers.Select(h => h.Column)).Distinct().Order().ToList();
        var leftOut = Math.Max(0, numbers.Count - MostColumns);
        if (leftOut > 0) numbers.RemoveRange(MostColumns, leftOut);
        var headers = sheet.Headers.ToDictionary(h => h.Column, h => h.Text);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RowNumber };
        var columns = numbers.Select(n =>
        {
            var letter = SheetSplitter.Name(n);
            return new DataColumn(headers.TryGetValue(n, out var header) && Tidy(header) is { Length: > 0 } called ? Unique(names, called, $" ({letter})", more => $" ({letter} {more})") : Unique(names, $"column {letter}", " (2)", more => $" ({more})"), n);
        }).ToList();
        var places = numbers.Index().ToDictionary(n => n.Item, n => n.Index);

        // The words of a merged cell hold in every row it reaches into. A number does not: added up, it would count once for each.
        var reaching = new Dictionary<int, (int LastRow, DataCell Cell)>();
        var data = new List<DataRow>(rows.Count);
        foreach (var block in rows)
        {
            var cells = new DataCell?[numbers.Count];
            foreach (var cell in block.Row!.Cells)
            {
                if (!places.TryGetValue(cell.Column, out var place)) continue;
                var shown = Tidy(text[(block.Start + cell.Start)..(block.Start + cell.End)]);
                cells[place] = new DataCell(shown, Behind(shown, cell.Number));
                reaching.Remove(cell.Column);
                if (cell.LastRow > block.Row.Row && cells[place]!.Number is null && AsShown(shown) is null) reaching[cell.Column] = (cell.LastRow, cells[place]!);
            }

            foreach (var (column, (last, cell)) in reaching)
                if (last >= block.Row.Row) cells[places[column]] ??= cell;
            data.Add(new DataRow(block.Row.Row, cells));
        }

        return new DataTable(name, sheet.Name, columns, data, leftOut);
    }

    /// <summary>
    /// Words with single spaces. Two of them, or a line break, look like one in a sheet, and whoever writes a query then finds nothing.
    /// A quote keeps them as they are.
    /// </summary>
    private static string Tidy(string words) => Spaces().Replace(words, " ").Trim();

    /// <summary>The number of a cell, when it is what the sheet shows. A date is a number in the file as well, but not in the sheet.</summary>
    private static double? Behind(string shown, double? number)
    {
        if (number is not { } value || Digits().Matches(shown) is not [var only]) return null;
        var digits = only.Value.Replace(",", "", StringComparison.Ordinal);
        if (!double.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var said)) return null;
        var half = 0.500001 * Math.Pow(10, digits.IndexOf('.') is >= 0 and var point ? point + 1 - digits.Length : 0);
        return Math.Abs(Math.Abs(value) * (shown.Contains('%') ? 100 : 1) - said) <= half ? value : null;
    }

    /// <summary>The number a text says, such as 1,200; null when it says something else. What begins with a zero is a code.</summary>
    public static double? AsShown(string text) =>
        Plain().IsMatch(text) ? double.Parse(text.Replace(",", "", StringComparison.Ordinal), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) : null;

    private static string Unique(HashSet<string> taken, string name, string second, Func<int, string> further)
    {
        var unique = name;
        for (var n = 2; !taken.Add(unique); n++) unique = name + (n == 2 ? second : further(n));
        return unique;
    }

    /// <summary>A name that a database takes for a table.</summary>
    private static string Speakable(string name) => name.Length == 0 ? "sheet" : name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ? $"sheet {name}" : name;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\d[\d,]*(\.\d+)?")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^-?(\d{1,3}(,\d{3}){1,4}|0|[1-9]\d{0,14})(\.\d{1,10})?$")]
    private static partial Regex Plain();
}

/// <summary>What the cells of a column are.</summary>
internal enum ColumnKind
{
    /// <summary>Words, or codes such as 0012.</summary>
    Text,

    /// <summary>Numbers only.</summary>
    Number,

    /// <summary>Numbers, and words in some rows.</summary>
    Mixed,
}

/// <summary>Which part of a table a query was answered from.</summary>
/// <param name="Table">The table.</param>
/// <param name="Columns">The columns the database read, in the order of the sheet.</param>
/// <param name="Rows">The numbers of the rows that met the conditions; null where the query is too involved to tell.</param>
internal sealed record UsedTable(DataTable Table, IReadOnlyList<DataColumn> Columns, IReadOnlyList<int>? Rows);

/// <summary>The answer to a query.</summary>
/// <param name="Columns">The names of the columns of the answer.</param>
/// <param name="Rows">Its rows; null is an empty cell.</param>
/// <param name="IsMore">Whether there are more rows than are given.</param>
/// <param name="Used">What it was made from, as the database says, not the query's author.</param>
/// <param name="TotalRows">The rows among those used that seem to be totals of others.</param>
internal sealed record QueryAnswer(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool IsMore, IReadOnlyList<UsedTable> Used, IReadOnlyList<int> TotalRows);

/// <summary>Why a query has no answer.</summary>
internal sealed class QueryException(string rule, string message) : Exception(message)
{
    public string Rule => rule;
}

/// <summary>Writes a cell as its text, or as its text and number.</summary>
internal sealed class DataCellConverter : JsonConverter<DataCell>
{
    public override DataCell? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new DataCell(reader.GetString()!);
        reader.Read();
        var text = reader.GetString()!;
        reader.Read();
        var number = reader.GetDouble();
        reader.Read();
        return new DataCell(text, number);
    }

    public override void Write(Utf8JsonWriter writer, DataCell value, JsonSerializerOptions options)
    {
        if (value.Number is not { } number)
        {
            writer.WriteStringValue(value.Text);
            return;
        }

        writer.WriteStartArray();
        writer.WriteStringValue(value.Text);
        writer.WriteNumberValue(number);
        writer.WriteEndArray();
    }
}
