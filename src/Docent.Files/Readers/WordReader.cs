using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docent.Core;
using Undoc;

namespace Docent.Readers;

/// <summary>Word documents, new (DOCX) and old (DOC).</summary>
internal static partial class WordReader
{
    /// <summary>How the container of Word 97 files begins. Word's older formats have none, so what fails within it is a broken file or no Word file.</summary>
    private static ReadOnlySpan<byte> Compound => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UndocDocument.ParseBytes(content);
            using var json = Json.Parse(document.ToJson(false));
            var builder = new ExtractionBuilder();
            var (hidden, comments) = (0, 0);
            var margins = new HashSet<string>();
            foreach (var section in json.RootElement.Each("sections"))
            {
                AddMargin(builder, section, "header", margins, ref hidden);
                foreach (var block in section.Each("content").Concat(section.Each("notes")))
                {
                    // What a reviewer wrote beside the text is not what the document says.
                    if (block.Part("comment") is not null) comments++;
                    else if (block.Word("type") is null) AddNote(builder, block, ref hidden);
                    else Add(builder, block, ref hidden);
                }

                AddMargin(builder, section, "footer", margins, ref hidden);
            }

            var others = new List<string>();
            if (hidden > 0) others.Add($"it holds {hidden} characters of hidden text, which are left out");
            if (comments > 0) others.Add($"{comments} {(comments == 1 ? "comment was" : "comments were")} left out");
            return others.Count == 0 ? builder.Build() : builder.Build(DocumentReason.Partial, string.Join("; ", others));
        }
        catch (UndocException e)
        {
            return e.Kind == UndocErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UndocErrorKind.UnsupportedFormat && !content.AsSpan().StartsWith(Compound) ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of Word's format")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a Word document");
        }
    }

    /// <summary>
    /// What stands above or below every page, such as the number of the document and the date of its revision: once, however many pages
    /// and sections repeat it. The number of a page is none of it; the file holds the one that was last shown, which is right for one page at most.
    /// </summary>
    private static void AddMargin(ExtractionBuilder builder, JsonElement section, string margin, HashSet<string> known, ref int hidden)
    {
        foreach (var paragraph in section.Each(margin))
        {
            var text = Words(paragraph, ref hidden);
            if (text.Any(char.IsLetter) && !PageNumber().IsMatch(text) && known.Add(text.Trim())) builder.Add(text);
        }
    }

    [GeneratedRegex(@"^\W*(?:page|p\.?|쪽|페이지)?\W*\d+\W*(?:(?:of|중)?\W*\d+)?\W*(?:pages?|쪽|페이지)?\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageNumber();

    private static void Add(ExtractionBuilder builder, JsonElement block, ref int hidden)
    {
        switch (block.Word("type"))
        {
            case "Paragraph":
                builder.Add(Words(block, ref hidden), block.Word("heading") is ['H', var level] ? level - '0' : 0);
                break;
            case "Table":
                AddTable(builder, block, ref hidden);
                break;
            case "Note":
                AddNote(builder, block, ref hidden);
                break;
        }
    }

    private static void AddNote(ExtractionBuilder builder, JsonElement note, ref int hidden)
    {
        foreach (var block in note.Each("content"))
            if (block.Part("type") is null) builder.Add(Words(block, ref hidden));
            else Add(builder, block, ref hidden);
    }

    private static void AddTable(ExtractionBuilder builder, JsonElement table, ref int hidden)
    {
        var rows = table.Each("rows").ToArray();
        var laid = new List<IReadOnlyList<GridCell>>();
        foreach (var row in rows)
        {
            var cells = new List<GridCell>();
            foreach (var cell in row.Each("cells"))
            {
                var words = new List<string>();
                foreach (var paragraph in cell.Each("content")) words.Add(Words(paragraph, ref hidden));
                cells.Add(new GridCell(string.Join(' ', words), (int)cell.Number("col_span"), (int)cell.Number("row_span")));
            }

            laid.Add(cells);
        }

        var inside = 0;
        builder.AddTable(laid, after: at =>
        {
            foreach (var nested in rows[at].Each("cells").SelectMany(c => c.Each("nested_tables"))) AddTable(builder, nested, ref inside);
        });
        hidden += inside;
    }

    /// <summary>The words of a paragraph, after the number Word counts for it: «제3조» is how others refer to it. A bullet only says that this is a list.</summary>
    /// <param name="paragraph">The paragraph.</param>
    /// <param name="hidden">Raised by the characters that are not shown: hidden text in Word, a shape in PowerPoint whose eye is closed. Who opens the document does not find them, so they are not quoted.</param>
    internal static string Words(JsonElement paragraph, ref int hidden)
    {
        var text = new StringBuilder();
        var shown = true;
        foreach (var run in paragraph.Each("runs"))
        {
            // What the author struck out with tracked changes is not in the document any more.
            if (run.Word("revision") == "deleted") continue;
            if (run.Part("style") is { } style && style.Is("hidden"))
            {
                var length = (run.Word("text") ?? "").Count(c => !char.IsWhiteSpace(c));
                hidden += length;
                shown &= length == 0;
                continue;
            }

            text.Append(run.Word("text"));
            if (run.Is("line_break")) text.Append('\n');
        }

        // The number of a paragraph that is hidden as a whole is not shown either.
        if ((shown || text.ToString().Trim().Length > 0) && paragraph.Part("list_info") is { } list && list.Word("list_type") == "numbered" && list.Word("marker_text") is { Length: > 0 } number) text.Insert(0, number + " ");
        return text.ToString();
    }
}
