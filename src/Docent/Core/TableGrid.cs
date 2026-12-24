namespace Docent.Core;

/// <summary>A cell of a table as a file gives it: only where it begins, with how far it reaches.</summary>
/// <param name="Text">Its words.</param>
/// <param name="Columns">How many columns it takes.</param>
/// <param name="Rows">How many rows it takes, from its own downwards.</param>
internal readonly record struct GridCell(string Text, int Columns = 1, int Rows = 1);

/// <summary>Puts the cells of a table in their columns. Files leave out the places that a merged cell covers, so that the cells after them would move to the left, under the wrong heading.</summary>
internal static class TableGrid
{
    /// <summary>What a file may claim as the width of a table. One that says more is wrong, and must not cost memory.</summary>
    private const int Widest = 1_000;

    /// <summary>
    /// The rows with a place for each column. A merged cell stands where it begins, and the other places it covers are empty: its words are in the document once.
    /// Columns in which nothing begins are left out; forms have many of them, for the sake of their layout.
    /// </summary>
    public static IReadOnlyList<string[]> Lay(IReadOnlyList<IReadOnlyList<GridCell>> rows)
    {
        var laid = new List<SortedDictionary<int, string>>(rows.Count);
        var covered = new List<int>(); // for each column, how many of the rows to come a cell above reaches into
        foreach (var row in rows)
        {
            var places = new SortedDictionary<int, string>();
            var column = 0;
            var reach = new List<(int Column, int Rows)>();
            foreach (var cell in row)
            {
                while (column < covered.Count && covered[column] > 0) column++;
                places[column] = cell.Text;
                for (var last = Math.Min(column + Math.Max(cell.Columns, 1), Math.Max(Widest, column + 1)); column < last; column++) reach.Add((column, Math.Max(cell.Rows, 1)));
            }

            for (var i = 0; i < covered.Count; i++) covered[i] = Math.Max(covered[i] - 1, 0);
            foreach (var (at, down) in reach)
            {
                while (covered.Count <= at) covered.Add(0);
                covered[at] = Math.Max(covered[at], down - 1);
            }

            laid.Add(places);
        }

        var columns = laid.SelectMany(p => p.Where(c => !string.IsNullOrWhiteSpace(c.Value)).Select(c => c.Key)).Distinct().Order().ToArray();
        return [.. laid.Select(places => columns.Select(c => places.GetValueOrDefault(c) ?? "").ToArray())];
    }
}
