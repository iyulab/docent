using System.Text;

namespace Docent.Core;

/// <summary>What a reader got out of a file: the document's own words, and where its blocks are in them.</summary>
/// <param name="Text">The text that is kept. Nothing changes it afterwards, so positions in it stay true.</param>
/// <param name="Blocks">Its headings, paragraphs and table rows, in order and without overlap.</param>
/// <param name="Reason">Why the document, or with <see cref="DocumentReason.Partial"/> a part of it, could not be read.</param>
/// <param name="Detail">The reason in words.</param>
internal sealed record Extraction(string Text, IReadOnlyList<Block> Blocks, string? Reason = null, string? Detail = null)
{
    public static Extraction Unreadable(string reason, string detail) => new("", [], reason, detail);
}

/// <summary>A stretch of an extraction.</summary>
/// <param name="Start">Its first character.</param>
/// <param name="End">After its last character.</param>
/// <param name="Heading">Its level from 1 when it is a heading, otherwise 0.</param>
/// <param name="Page">The page it is on, from 1, in formats that have pages.</param>
internal readonly record struct Block(int Start, int End, int Heading, int? Page);

/// <summary>Puts an extraction together, one block per line.</summary>
internal sealed class ExtractionBuilder
{
    private readonly StringBuilder _text = new();
    private readonly List<Block> _blocks = [];

    /// <summary>How many blocks there are so far.</summary>
    public int Count => _blocks.Count;

    /// <summary>The text there is so far.</summary>
    public string Text => _text.ToString();

    /// <summary>Adds a block unless it is blank.</summary>
    public void Add(string text, int heading = 0, int? page = null)
    {
        text = Storable(text).Trim();
        if (text.Length == 0) return;
        if (_text.Length > 0) _text.Append('\n');
        var start = _text.Length;
        _text.Append(text);
        _blocks.Add(new Block(start, _text.Length, heading, page));
    }

    /// <summary>Adds the rows of a table, each cell in its column.</summary>
    /// <param name="rows">The rows, with the cells that begin in them.</param>
    /// <param name="page">The page the table is on.</param>
    /// <param name="after">Called after each row with its number, for what stands inside its cells and is no line of its own.</param>
    public void AddTable(IEnumerable<IReadOnlyList<GridCell>> rows, int? page = null, Action<int>? after = null)
    {
        foreach (var (at, row) in TableGrid.Lay([.. rows]).Index())
        {
            AddRow(row, page);
            after?.Invoke(at);
        }
    }

    /// <summary>Adds a table row, its cells side by side.</summary>
    private void AddRow(IEnumerable<string> cells, int? page = null)
    {
        var row = cells.Select(c => c.Trim().ReplaceLineEndings(" ")).ToArray();
        if (row.Any(c => c.Length > 0)) Add(string.Join(" | ", row), 0, page);
    }

    /// <summary>The extraction; without any text it counts as one that holds none.</summary>
    public Extraction Build(string? reason = null, string? detail = null) => _blocks.Count == 0
        ? Extraction.Unreadable(reason is null or DocumentReason.Partial ? DocumentReason.NoText : reason, (reason is null or DocumentReason.Partial ? null : detail) ?? "it holds no text; docent does not read text out of pictures")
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
