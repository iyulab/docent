using System.Globalization;
using System.Text;

namespace Docent.Core;

/// <summary>A cell within the line of its row.</summary>
/// <param name="Column">Its column, from 1.</param>
/// <param name="Start">Where its words start in the line.</param>
/// <param name="End">After its last character.</param>
/// <param name="LastColumn">The last column it reaches into, when cells are merged.</param>
/// <param name="LastRow">The last row it reaches into.</param>
/// <param name="Number">The number the file has there; null when it has words.</param>
internal readonly record struct SheetCell(int Column, int Start, int End, int LastColumn, int LastRow, double? Number = null);

/// <summary>Where a line of a workbook's text stands in it.</summary>
/// <param name="Sheet">The number of its sheet in <see cref="Extraction.Sheets"/>.</param>
/// <param name="Row">The row, from 1, as the sheet shows it.</param>
/// <param name="Cells">The cells that hold something, in order.</param>
/// <param name="IsComment">Whether the line is a comment on its one cell.</param>
internal sealed record SheetRow(int Sheet, int Row, IReadOnlyList<SheetCell> Cells, bool IsComment);

/// <summary>What stands above a column.</summary>
internal readonly record struct ColumnHeader(int Column, string Text);

/// <summary>A sheet of a workbook, or one of several tables below each other in it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="HeaderFrom">The first row of the headers; 0 when there are none.</param>
/// <param name="HeaderTo">The last row of the headers.</param>
/// <param name="Headers">What stands above each column.</param>
internal sealed record Sheet(string Name, int HeaderFrom, int HeaderTo, IReadOnlyList<ColumnHeader> Headers);

/// <summary>
/// Cuts the rows of a sheet into passages. A passage holds whole rows, as many as fit. Only a row that is too long for one passage is
/// cut, between two cells, and then no other row is in its passages. The headers are no part of a passage: they are given beside it,
/// and searched with it.
/// </summary>
internal sealed class SheetSplitter(Extraction extraction, Func<string, string, bool> fits, Func<int, int, string, IEnumerable<(int Start, int End)>> cut)
{
    /// <summary>What is said about a passage beside its words is cut off here, each part of it, or it would leave them no room.</summary>
    private const int LongestHeader = 60, LongestAbove = 120, MostHeaders = 300;

    /// <summary>Rows are facts of their own: with fewer of them in a passage, the one that is asked for stands out more.</summary>
    private const int LongestOfRows = 250;

    private readonly List<(int Block, SheetCell Cell)> _reaching = [];

    /// <summary>The passages of the rows from one block up to another, all of one sheet.</summary>
    public IEnumerable<(int Start, int End, PassageOrigin Origin, string SearchText)> Split(int from, int to)
    {
        var blocks = extraction.Blocks;
        Look(from, to);
        var at = from;
        while (at < to)
        {
            var row = blocks[at].Row!;
            var sheet = extraction.Sheets![row.Sheet];
            if (row.IsComment)
            {
                // Searched with the words of its cell or row, it would come before the row itself.
                foreach (var (start, end) in cut(blocks[at].Start, blocks[at].End, ""))
                    yield return (start, end, Origin(sheet, row.Cells, row.Row, row.Cells.Max(c => c.LastRow), isComment: true), "");
                at++;
                continue;
            }

            // What the headers name begins after them.
            var isAbove = row.Row <= sheet.HeaderTo;
            var last = at;
            while (last + 1 < to && blocks[last + 1].Row is { IsComment: false } next && next.Row <= sheet.HeaderTo == isAbove && Fits(at, last + 1)) last++;
            if (last > at || Fits(at, at))
            {
                var cells = Cells(at, last);
                yield return (blocks[at].Start, blocks[last].End, Origin(sheet, cells, row.Row, blocks[last].Row!.Row) with { CoveredCells = Covered(at, last) }, Search(sheet, cells, at));
            }
            else
            {
                // A place between two pieces belongs to the first of them.
                var parts = Parts(sheet, at).ToList();
                foreach (var (i, part) in parts.Index())
                    yield return part with { Origin = part.Origin with { CoveredCells = Covered(at, at, i == 0 ? 0 : part.Start, i + 1 < parts.Count ? parts[i + 1].Start : int.MaxValue) } };
            }

            at = last + 1;
        }

        bool Fits(int first, int end)
        {
            var cells = Cells(first, end);
            if (end > first && blocks[end].End - blocks[first].Start > LongestOfRows) return false;
            return fits(Search(extraction.Sheets![blocks[first].Row!.Sheet], cells, first), extraction.Text[blocks[first].Start..blocks[end].End]);
        }
    }

    /// <summary>A row in pieces, each of as many cells as fit. A cell that is too long by itself is cut like any text.</summary>
    private IEnumerable<(int Start, int End, PassageOrigin Origin, string SearchText)> Parts(Sheet sheet, int at)
    {
        var block = extraction.Blocks[at];
        var row = block.Row!;
        var i = 0;
        while (i < row.Cells.Count)
        {
            var most = 0;
            for (var (low, high) = (i + 1, row.Cells.Count); low <= high;)
            {
                var middle = (low + high) / 2;
                if (fits(Search(i, middle), TextOf(i, middle))) (most, low) = (middle, middle + 1);
                else high = middle - 1;
            }

            var to = Math.Max(most, i + 1);
            var cells = row.Cells.Skip(i).Take(to - i).ToList();
            var origin = Origin(sheet, cells, row.Row, row.Row);
            var (start, end) = (block.Start + row.Cells[i].Start, block.Start + row.Cells[to - 1].End);
            if (most > 0) yield return (start, end, origin, Search(i, to));
            else
                foreach (var piece in cut(start, end, Search(i, to))) yield return (piece.Start, piece.End, origin, Search(i, to));
            i = to;
        }

        string TextOf(int first, int end) => extraction.Text[(block.Start + row.Cells[first].Start)..(block.Start + row.Cells[end - 1].End)];

        // Away from the start of the row nothing else says which row it is.
        string Search(int first, int end) => Joined(this.Search(sheet, [.. row.Cells.Skip(first).Take(end - first)], at), first == 0 ? "" : Short(TextOf(0, 1), LongestAbove));
    }

    /// <summary>The places in these rows that merged cells cover; null when there are none.</summary>
    private List<CoveredCell>? Covered(int first, int last, int from = 0, int until = int.MaxValue)
    {
        List<CoveredCell>? covered = null;
        for (var i = first; i <= last; i++)
            foreach (var place in extraction.Blocks[i].Covered ?? [])
                if (extraction.Blocks[i].Start + place.At is var at && at >= from && at < until)
                    (covered ??= []).Add(new CoveredCell(i - first + 1, place.Column, Splitter.Short(place.Text), place.IsFromAbove, place.Cell));
        return covered;
    }

    private List<SheetCell> Cells(int first, int last) => [.. Enumerable.Range(first, last - first + 1).SelectMany(i => extraction.Blocks[i].Row!.Cells)];

    /// <summary>What a passage is searched with besides its words: the sheet, the headers of its columns, and merged cells that reach into it from above.</summary>
    private string Search(Sheet sheet, IReadOnlyList<SheetCell> cells, int first)
    {
        var row = extraction.Blocks[first].Row!.Row;
        var above = new List<string>();
        foreach (var (block, cell) in _reaching)
        {
            if (block >= first) break;
            if (cell.LastRow >= row && extraction.Blocks[block].Row!.Row > sheet.HeaderTo) above.Add(Short(extraction.Text[(extraction.Blocks[block].Start + cell.Start)..(extraction.Blocks[block].Start + cell.End)], LongestAbove));
        }

        return Joined([sheet.Name, row <= sheet.HeaderTo ? "" : Headers(sheet, cells), .. above]);
    }

    /// <summary>Notes which cells reach into the rows below them.</summary>
    private void Look(int from, int to)
    {
        _reaching.Clear();
        for (var i = from; i < to; i++)
        {
            if (extraction.Blocks[i].Row is not { IsComment: false } row) continue;
            foreach (var cell in row.Cells.Where(c => c.LastRow > row.Row)) _reaching.Add((i, cell));
        }
    }

    private static PassageOrigin Origin(Sheet sheet, IReadOnlyList<SheetCell> cells, int firstRow, int lastRow, bool isComment = false)
    {
        var (first, last) = (cells.Min(c => c.Column), cells.Max(c => c.LastColumn));
        var origin = new PassageOrigin(Sheet: sheet.Name, Cells: Range(first, firstRow, last, lastRow), IsComment: isComment);
        if (firstRow <= sheet.HeaderTo || Headers(sheet, cells) is not { Length: > 0 } headers) return origin;
        return origin with { ColumnHeaders = headers, HeaderCells = Range(first, sheet.HeaderFrom, last, sheet.HeaderTo) };
    }

    private static string Headers(Sheet sheet, IReadOnlyList<SheetCell> cells)
    {
        var (first, last) = (cells.Min(c => c.Column), cells.Max(c => c.LastColumn));
        return string.Join(" | ", sheet.Headers.Where(h => h.Column >= first && h.Column <= last).Take(MostHeaders).Select(h => Short(h.Text, LongestHeader)));
    }

    /// <summary>A stretch of cells as a sheet names it: <c>B6</c> or <c>A4:D8</c>.</summary>
    internal static string Range(int firstColumn, int firstRow, int lastColumn, int lastRow)
    {
        var first = Name(firstColumn) + firstRow.ToString(CultureInfo.InvariantCulture);
        return firstColumn == lastColumn && firstRow == lastRow ? first : $"{first}:{Name(lastColumn)}{lastRow.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The letters of a column, from 1.</summary>
    internal static string Name(int column)
    {
        var name = new StringBuilder();
        for (; column > 0; column = (column - 1) / 26) name.Insert(0, (char)('A' + (column - 1) % 26));
        return name.ToString();
    }

    private static string Joined(params IEnumerable<string> parts) => string.Join('\n', parts.Where(p => p.Length > 0));

    private static string Short(string text, int longest) => text.Length <= longest ? text : text[..(char.IsHighSurrogate(text[longest - 1]) ? longest - 1 : longest)];
}
