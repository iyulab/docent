namespace Docent;

/// <summary>What the cells of a column are.</summary>
public enum TableColumnKind
{
    /// <summary>Words, or codes such as 0012.</summary>
    Text,

    /// <summary>Numbers only.</summary>
    Number,

    /// <summary>Numbers, and words in some rows. Adding such a column up is an error until those rows are left out.</summary>
    Mixed,
}

/// <summary>A column of a table.</summary>
/// <param name="Name">Its name in a query: what stands above it or, where nothing does, <c>column B</c>. No two of a table have the same.</param>
/// <param name="Letter">Its letter in the sheet.</param>
/// <param name="Kind">What its cells are.</param>
public sealed record TableColumn(string Name, string Letter, TableColumnKind Kind);

/// <summary>A table of a workbook that can be asked. Every table has the column <c>row_number</c> besides, the number of the row in the sheet.</summary>
/// <param name="Name">Its name in a query: that of its sheet, with a number where two would be the same.</param>
/// <param name="Sheet">The name of its sheet.</param>
/// <param name="RowCount">How many rows below the headers hold something.</param>
/// <param name="Columns">Its columns, in the order of the sheet.</param>
/// <param name="ColumnsLeftOut">How many columns more the sheet has than can be asked.</param>
public sealed record DocumentTable(string Name, string Sheet, int RowCount, IReadOnlyList<TableColumn> Columns, int ColumnsLeftOut = 0);

/// <summary>The tables of a document.</summary>
/// <param name="Document">The document they were read from. When it is partial, rows or whole sheets can be missing, and its detail says which.</param>
/// <param name="Tables">The tables, in the order of the sheets.</param>
public sealed record DocumentTables(DocumentInfo Document, IReadOnlyList<DocumentTable> Tables);

/// <summary>Rows that follow each other, by their numbers in the sheet.</summary>
/// <param name="From">The first.</param>
/// <param name="To">The last.</param>
public sealed record RowRange(int From, int To)
{
    /// <summary>For example <c>5-12</c>, or <c>19</c> for a single row.</summary>
    public override string ToString() => From == To ? $"{From}" : $"{From}-{To}";

    internal static IReadOnlyList<RowRange> Of(IReadOnlyList<int> rows)
    {
        var ranges = new List<RowRange>();
        foreach (var row in rows)
        {
            if (ranges.Count > 0 && row <= ranges[^1].To + 1) ranges[^1] = ranges[^1] with { To = row };
            else ranges.Add(new RowRange(row, row));
        }

        return ranges;
    }
}

/// <summary>A part of a workbook that an answer was made from, as the database tells it and not whoever wrote the query.</summary>
/// <param name="Table">The name of the table.</param>
/// <param name="Sheet">The name of its sheet.</param>
/// <param name="Columns">The columns that were read, also those only a condition names.</param>
/// <param name="Rows">The rows that met the conditions; null when that cannot be told, as for a query over several tables or one with a <c>WITH</c>.</param>
/// <param name="RowCount">How many rows they are; null when <paramref name="Rows"/> is.</param>
public sealed record TableSource(string Table, string Sheet, IReadOnlyList<TableColumn> Columns, IReadOnlyList<RowRange>? Rows, int? RowCount)
{
    /// <summary>For example <c>sheet Orders, Region (A), Quantity (C), 3 rows: 2, 4-5</c>.</summary>
    public override string ToString() => string.Join(", ", (string[])[$"sheet {Sheet}", .. Columns.Select(c => $"{c.Name} ({c.Letter})")])
        + (Rows is null ? "" : $", {(RowCount == 1 ? "1 row" : $"{RowCount} rows")}{(Rows.Count == 0 ? "" : ": " + string.Join(", ", Rows))}");
}

/// <summary>The answer to a query over the tables of a document.</summary>
/// <param name="Document">The document that was asked. When it is partial, the answer can lack what was left out.</param>
/// <param name="Columns">The names of the columns of the answer.</param>
/// <param name="Rows">Its rows, at most 100. A number is written without separators and with a point; null is an empty cell.</param>
/// <param name="IsMore">Whether there are more rows than <paramref name="Rows"/> holds.</param>
/// <param name="MadeFrom">What it was made from. Show it beside the answer: a query can be right and still ask a column that is not the one meant.</param>
/// <param name="TotalRows">Rows of the sheet that seem to be totals of others, and were counted or added up like the rest.</param>
public sealed record TableAnswer(
    DocumentInfo Document, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool IsMore, IReadOnlyList<TableSource> MadeFrom, IReadOnlyList<int> TotalRows);
