using System.Text;

namespace Docent.Core;

/// <summary>What a reader got out of a file: the document's own words, and where its blocks are in them.</summary>
/// <param name="Text">The text that is kept. Nothing changes it afterwards, so positions in it stay true.</param>
/// <param name="Blocks">Its headings, paragraphs and table rows, in order and without overlap.</param>
/// <param name="Reason">Why the document, or with <see cref="DocumentReason.Partial"/> a part of it, could not be read.</param>
/// <param name="Detail">The reason in words.</param>
internal sealed record Extraction(string Text, IReadOnlyList<Block> Blocks, string? Reason = null, string? Detail = null)
{
    /// <summary>What there is to say about the pages; null in formats that have none.</summary>
    public PageNeeds? Needs { get; init; }

    /// <summary>How far the pages were read; null in formats that have none.</summary>
    public PageFacts? Pages { get; init; }

    /// <summary>The sheets of a workbook, by the number its rows name; null for other documents.</summary>
    public IReadOnlyList<Sheet>? Sheets { get; init; }

    public static Extraction Unreadable(string reason, string detail) => new("", [], reason, detail);
}

/// <summary>A stretch of an extraction.</summary>
/// <param name="Start">Its first character.</param>
/// <param name="End">After its last character.</param>
/// <param name="Heading">Its level from 1 when it is a heading, otherwise 0.</param>
/// <param name="Page">The page it is on, from 1, in formats that have pages.</param>
/// <param name="ReadBy">The model that read it from a picture; null when the words are the file's own.</param>
/// <param name="Row">What of a workbook it is; null in other documents.</param>
/// <param name="IsNotes">Whether it is what the speaker noted for the slide.</param>
internal readonly record struct Block(int Start, int End, int Heading, int? Page, string? ReadBy = null, SheetRow? Row = null, bool IsNotes = false)
{
    /// <summary>The places in this row of a table that a merged cell covers, or may; null when there are none.</summary>
    public IReadOnlyList<CoveredPlace>? Covered { get; init; }
}

/// <summary>A place in a row of a table that is empty because a merged cell covers it.</summary>
/// <param name="At">Where it is in the row's line, from the start of the block.</param>
/// <param name="Column">Its place among the row's cells, from 1.</param>
/// <param name="Text">What the merged cell says.</param>
/// <param name="IsFromAbove">Whether the merged cell begins in a row above.</param>
/// <param name="Cell">Its address in a workbook; null in other documents.</param>
/// <param name="IsGuess">Whether nothing more is known than that the table seems to go on from the page before, where <paramref name="Text"/> stands above this place.</param>
internal readonly record struct CoveredPlace(int At, int Column, string Text, bool IsFromAbove, string? Cell = null, bool IsGuess = false);

/// <summary>What a reader could not see on the pages of a file.</summary>
/// <param name="Count">How many pages there are.</param>
/// <param name="Missing">Pages that show something and gave no words, or not all.</param>
/// <param name="Pictured">Pages that are mostly a picture, besides the words they gave.</param>
/// <param name="Sparse">Pages with hardly any words that show something else as well. Nothing says that words are missing.</param>
/// <param name="Broken">Those of the missing whose parts or fonts are broken, so that their picture may lack the same.</param>
/// <param name="Others">What else was left out, in words.</param>
/// <param name="AreSlides">Whether the pages are slides, to call them so.</param>
/// <param name="CanBeDrawn">Whether there is a way to see the pictures at all.</param>
internal sealed record PageNeeds(int Count, IReadOnlyList<int> Missing, IReadOnlyList<int> Pictured, IReadOnlyList<int> Sparse, IReadOnlyList<int> Broken, IReadOnlyList<string> Others, bool AreSlides = false, bool CanBeDrawn = true)
{
    /// <summary>The pages worth a look at their picture, in order.</summary>
    public IReadOnlyList<int> Wanted() => CanBeDrawn ? [.. Missing.Concat(Pictured).Concat(Sparse).Order()] : [];

    /// <summary>The extraction as it is when nobody looks at the pictures of the pages.</summary>
    public Extraction Told(ExtractionBuilder builder)
    {
        if (builder.Count == 0 && Broken.Count > 0) return With(Extraction.Unreadable(DocumentReason.Damaged, "its letters cannot be told: its pages are broken, or the fonts do not say what the letters stand for"));
        if (builder.Count == 0 && Others.Count > 0) return With(Extraction.Unreadable(DocumentReason.NoText, $"it holds no other text: {string.Join("; ", Others)}"));
        var details = new List<string>();
        if (Missing.Count > 0) details.Add($"{Name(Missing)} could not be read, or not wholly");
        if (Pictured.Count > 0) details.Add($"what {Name(Pictured)} {(Pictured.Count == 1 ? "shows" : "show")} is mostly a picture, and words that are part of it are not read");
        details.AddRange(Others);
        return With(details.Count == 0 ? builder.Build() : builder.Build(DocumentReason.Partial, string.Join("; ", details)));

        Extraction With(Extraction read) => read with { Needs = this, Pages = Unseen() };
    }

    /// <summary>Pages by their numbers.</summary>
    public string Name(IReadOnlyList<int> pages) => DocumentPages.Name(pages, AreSlides);

    /// <summary>How far the pages were read while nobody looked at the pictures.</summary>
    public PageFacts Unseen() => new(Count, Wanted().Count, 0, null, null, 0, null, [.. Missing.Concat(Pictured).Order()], 0, AreSlides);
}

/// <summary>Puts an extraction together, one block per line.</summary>
internal sealed class ExtractionBuilder
{
    private readonly StringBuilder _text = new();
    private readonly List<Block> _blocks = [];

    public ExtractionBuilder()
    {
    }

    /// <summary>Goes on after what was extracted before.</summary>
    public ExtractionBuilder(Extraction before)
    {
        _text.Append(before.Text);
        _blocks.AddRange(before.Blocks);
    }

    /// <summary>How many blocks there are so far.</summary>
    public int Count => _blocks.Count;

    /// <summary>The text there is so far.</summary>
    public string Text => _text.ToString();

    /// <summary>Adds a block unless it is blank.</summary>
    public void Add(string text, int heading = 0, int? page = null, string? readBy = null, bool isNotes = false)
    {
        text = Storable(text).Trim();
        if (text.Length == 0) return;
        if (_text.Length > 0) _text.Append('\n');
        var start = _text.Length;
        _text.Append(text);
        _blocks.Add(new Block(start, _text.Length, heading, page, readBy, IsNotes: isNotes));
    }

    /// <summary>Adds a row of a sheet, or a comment on one of its cells.</summary>
    /// <param name="sheet">The number of the sheet.</param>
    /// <param name="row">The row's number as the sheet shows it.</param>
    /// <param name="cells">Its cells in order. An empty one keeps the place of its column.</param>
    /// <param name="comment">The words of the comment, when it is one.</param>
    /// <param name="covered">Which of the columns a merged cell covers in this row, by their place among <paramref name="cells"/> from 0. A place after the last cell stands at the end of the line.</param>
    public void AddRow(int sheet, int row, IReadOnlyList<(int Column, string Text, int LastColumn, int LastRow, double? Number)> cells, string? comment = null, IReadOnlyList<(int Place, int Column, string Text, bool IsFromAbove)>? covered = null)
    {
        var line = new StringBuilder();
        var places = new List<SheetCell>(cells.Count);
        var starts = new List<int>(cells.Count);
        foreach (var (column, text, lastColumn, lastRow, number) in cells)
        {
            if (line.Length > 0 || column > cells[0].Column) line.Append(line.Length > 0 ? " | " : "| ");
            var start = line.Length;
            starts.Add(start);
            line.Append(comment is null ? Storable(text) : Storable(comment));
            if (line.Length > start) places.Add(new SheetCell(column, start, line.Length, lastColumn, lastRow, number));
        }

        var before = _blocks.Count;
        Add(line.ToString());
        if (_blocks.Count == before) return;
        _blocks[^1] = _blocks[^1] with
        {
            Row = new SheetRow(sheet, row, places, comment is not null),
            Covered = covered is not { Count: > 0 } ? null
                : [.. covered.Select(c => new CoveredPlace(c.Place < starts.Count ? starts[c.Place] : line.Length, c.Place + 1, Storable(c.Text), c.IsFromAbove, SheetSplitter.Range(c.Column, row, c.Column, row)))],
        };
    }

    /// <summary>Adds the rows of a table, each cell in its column.</summary>
    /// <param name="rows">The rows, with the cells that begin in them.</param>
    /// <param name="page">The page the table is on.</param>
    /// <param name="after">Called after each row with its number, for what stands inside its cells and is no line of its own.</param>
    /// <param name="before">Where the table goes on from the page before; null when it does not.</param>
    public void AddTable(IEnumerable<IReadOnlyList<GridCell>> rows, int? page = null, Action<int>? after = null, GoingOn? before = null)
    {
        foreach (var (at, row) in TableGrid.Lay([.. rows], before).Index())
        {
            AddRow(row, page);
            after?.Invoke(at);
        }
    }

    /// <summary>Adds a table row, its cells side by side.</summary>
    private void AddRow(IReadOnlyList<GridPlace> cells, int? page = null)
    {
        var (line, covered) = (new StringBuilder(), new List<CoveredPlace>());
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0) line.Append(" | ");
            if (cells[i].CoveredBy is { } by) covered.Add(new CoveredPlace(line.Length, i + 1, Line(by), cells[i].IsFromAbove));
            else if (cells[i].Before is { } above) covered.Add(new CoveredPlace(line.Length, i + 1, Line(above), true, IsGuess: true));
            line.Append(Line(cells[i].Text));
        }

        if (cells.All(c => string.IsNullOrWhiteSpace(c.Text))) return;
        Add(line.ToString(), 0, page);
        if (covered.Count == 0) return;

        // The line is kept without the spaces at its ends.
        var spaces = line.Length - line.ToString().TrimStart().Length;
        var length = _blocks[^1].End - _blocks[^1].Start;
        _blocks[^1] = _blocks[^1] with { Covered = [.. covered.Select(c => c with { At = Math.Clamp(c.At - spaces, 0, length) })] };

        static string Line(string text) => Storable(text).Trim().ReplaceLineEndings(" ");
    }

    /// <summary>The extraction; without any text it counts as one that holds none.</summary>
    public Extraction Build(string? reason = null, string? detail = null) => _blocks.Count == 0
        ? Extraction.Unreadable(reason is null or DocumentReason.Partial ? DocumentReason.NoText : reason, (reason is null or DocumentReason.Partial ? null : detail) ?? "it holds no text; words in its pictures are not read")
        : new Extraction(_text.ToString(), _blocks, reason, detail);

    /// <summary>Replaces what no store can keep: NUL and halves of surrogate pairs.</summary>
    private static string Storable(string text)
    {
        if (!text.Contains('\0') && !Rules.HasLoneSurrogate(text)) return text;
        var clean = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) clean.Append(rune.Value == 0 ? "\uFFFD" : rune.ToString());
        return clean.ToString();
    }
}
