namespace Docent.Core;

/// <summary>A cell of a table as a file gives it: only where it begins, with how far it reaches.</summary>
/// <param name="Text">Its words.</param>
/// <param name="Columns">How many columns it takes.</param>
/// <param name="Rows">How many rows it takes, from its own downwards.</param>
internal readonly record struct GridCell(string Text, int Columns = 1, int Rows = 1);

/// <summary>A place in the grid of a table.</summary>
/// <param name="Text">The words of the cell that begins here; empty when none does.</param>
/// <param name="CoveredBy">The words of the merged cell that covers this place; null when none with words does.</param>
/// <param name="IsFromAbove">Whether that cell begins in a row above.</param>
internal readonly record struct GridPlace(string Text, string? CoveredBy = null, bool IsFromAbove = false);

/// <summary>Puts the cells of a table in their columns. Files leave out the places that a merged cell covers, so that the cells after them would move to the left, under the wrong heading.</summary>
internal static class TableGrid
{
    /// <summary>What a file may claim as the width of a table. One that says more is wrong, and must not cost memory.</summary>
    private const int Widest = 1_000;

    /// <summary>
    /// The rows with a place for each column. A merged cell stands where it begins, and the other places it covers have no text of their own, only a note of what covers them: its words are in the document once.
    /// Columns in which nothing begins are left out; forms have many of them, for the sake of their layout.
    /// </summary>
    public static IReadOnlyList<GridPlace[]> Lay(IReadOnlyList<IReadOnlyList<GridCell>> rows)
    {
        var laid = new List<SortedDictionary<int, GridPlace>>(rows.Count);
        var covered = new List<(int Rows, string Text)>(); // for each column, how many of the rows to come a cell above reaches into
        foreach (var row in rows)
        {
            var places = new SortedDictionary<int, GridPlace>();
            for (var i = 0; i < covered.Count; i++)
                if (covered[i].Rows > 0 && !string.IsNullOrWhiteSpace(covered[i].Text)) places[i] = new GridPlace("", covered[i].Text, IsFromAbove: true);
            var column = 0;
            var reach = new List<(int Column, int Rows, string Text)>();
            foreach (var cell in row)
            {
                while (column < covered.Count && covered[column].Rows > 0) column++;
                var first = column;
                for (var last = Math.Min(column + Math.Max(cell.Columns, 1), Math.Max(Widest, column + 1)); column < last; column++)
                {
                    places[column] = column == first ? new GridPlace(cell.Text) : new GridPlace("", string.IsNullOrWhiteSpace(cell.Text) ? null : cell.Text);
                    reach.Add((column, Math.Max(cell.Rows, 1), cell.Text));
                }
            }

            for (var i = 0; i < covered.Count; i++) covered[i] = (Math.Max(covered[i].Rows - 1, 0), covered[i].Text);
            foreach (var (at, down, text) in reach)
            {
                while (covered.Count <= at) covered.Add((0, ""));
                if (down - 1 > covered[at].Rows) covered[at] = (down - 1, text);
            }

            laid.Add(places);
        }

        var columns = laid.SelectMany(p => p.Where(c => !string.IsNullOrWhiteSpace(c.Value.Text)).Select(c => c.Key)).Distinct().Order().ToArray();
        return [.. laid.Select(places => columns.Select(c => places.GetValueOrDefault(c, new GridPlace(""))).ToArray())];
    }
}
