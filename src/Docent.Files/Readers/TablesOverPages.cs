using System.Text.Json;
using Docent.Core;

namespace Docent.Readers;

/// <summary>
/// Tells when the first table of a page goes on from the last one of the page before. A PDF file draws a table anew on each page and says nothing of it.
/// What tells is that the columns are as wide, and that nothing stands between the two but lines that other pages have as well, such as a running head.
/// </summary>
internal sealed class TablesOverPages
{
    /// <summary>How far the widths of a column may differ, in points.</summary>
    private const double Slack = 1.5;

    /// <summary>What stands on more than one page.</summary>
    private readonly HashSet<string> _running;

    private (double[] Widths, GridCell[][] Rows, IReadOnlyDictionary<int, string> Words)? _last, _before;
    private JsonElement[] _elements = [];

    public TablesOverPages(JsonElement document) => _running = [.. document.Each("pages")
        .SelectMany(p => p.Each("elements").Where(e => !IsTable(e)).Select(Line).Distinct())
        .CountBy(l => l).Where(l => l.Value > 1).Select(l => l.Key)];

    /// <summary>Goes to the next page.</summary>
    /// <param name="page">The page.</param>
    /// <param name="isBroken">Whether nothing on it is read.</param>
    public void Turn(JsonElement page, bool isBroken)
    {
        // Only a table with nothing of its own page below it can go on.
        _before = _elements.Reverse().FirstOrDefault(e => !IsRunning(e)) is { ValueKind: JsonValueKind.Object } end && IsTable(end) ? _last : null;
        _last = null;
        _elements = isBroken ? [] : [.. page.Each("elements")];
    }

    /// <summary>Takes the next table of the page.</summary>
    /// <returns>Where it goes on from the page before; null when it does not.</returns>
    public GoingOn? Next(JsonElement table, GridCell[][] rows)
    {
        double[] widths = [.. table.Each("column_widths").Select(w => w.GetDouble())];
        GoingOn? going = null;
        if (_last is null && _before is { } before && widths.Length > 0 && widths.Length == before.Widths.Length && widths.Zip(before.Widths).All(w => Math.Abs(w.First - w.Second) <= Slack)
            && table.Word("caption") is null && IsTable(_elements.First(e => !IsRunning(e))))
        {
            // The header is often printed again. How far its cells reach can be read differently on the two pages.
            var heads = 0;
            while (heads < Math.Min(rows.Length, before.Rows.Length) && Said(rows[heads]) is { Length: > 0 } said && said.SequenceEqual(Said(before.Rows[heads]))) heads++;
            going = new GoingOn(heads, before.Words);
        }

        _last = (widths, rows, TableGrid.Last(rows, going));
        return going;
    }

    private static string[] Said(GridCell[] row) => [.. row.Select(c => string.Concat(c.Text.Where(l => !char.IsWhiteSpace(l)))).Where(t => t.Length > 0)];

    private static bool IsTable(JsonElement element) => element.Word("type") == "table";

    private bool IsRunning(JsonElement element) => !IsTable(element) && Line(element) is var line && (line.Length == 0 || _running.Contains(line));

    /// <summary>The words of an element without spaces and digits, as the number of the page can be among them; empty when it has none.</summary>
    private static string Line(JsonElement element) => string.Concat((element.Word("content") ?? PdfReader.Words(element)).Where(c => !char.IsWhiteSpace(c) && !char.IsDigit(c)));
}
