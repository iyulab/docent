using System.Globalization;
using System.Text;
using System.Text.Json;
using Docent.Core;
using Unhwp;

namespace Docent.Readers;

/// <summary>Hangul documents, new (HWPX) and old (HWP 5.0).</summary>
internal static class HangulReader
{
    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UnhwpDocument.ParseBytes(content);

            // Such a file carries a notice in place of its text. The notice is not what the document says.
            if (document.IsDistribution) return Extraction.Unreadable(DocumentReason.Restricted, "its author saved it for distribution, which locks the text away from other programs");
            using var json = Json.Parse(document.ToJson(false));
            var builder = new ExtractionBuilder();
            var comments = 0;
            var margins = new HashSet<string>();
            foreach (var section in json.RootElement.Each("sections"))
            {
                AddMargin(builder, section, "header", margins, ref comments);
                foreach (var block in section.Each("content"))
                {
                    if (block.Part("Paragraph") is { } paragraph) Add(builder, paragraph, ref comments);
                    else if (block.Part("Table") is { } table) AddTable(builder, table, ref comments);
                }

                AddMargin(builder, section, "footer", margins, ref comments);
            }

            var skipped = json.RootElement.Each("skipped_sections").Count();
            var others = new List<string>();
            if (skipped > 0) others.Add($"{skipped} {(skipped == 1 ? "section" : "sections")} could not be read");
            if (comments > 0) others.Add($"{comments} {(comments == 1 ? "comment was" : "comments were")} left out");
            return others.Count == 0 ? builder.Build() : builder.Build(DocumentReason.Partial, string.Join("; ", others));
        }
        catch (UnhwpException e)
        {
            return e.Kind == UnhwpErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UnhwpErrorKind.UnsupportedFormat ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of Hangul's format")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a Hangul document");
        }
    }

    private static void Add(ExtractionBuilder builder, JsonElement paragraph, ref int comments)
    {
        var notes = new List<string>();
        builder.Add(Words(paragraph, notes, ref comments), Level(paragraph));
        foreach (var note in notes) builder.Add(note);
    }

    /// <summary>What stands above or below every page, such as the title or the number of the document: once, however many sections repeat it. A page number is none of it.</summary>
    private static void AddMargin(ExtractionBuilder builder, JsonElement section, string margin, HashSet<string> known, ref int comments)
    {
        foreach (var paragraph in section.Each(margin))
        {
            var text = Words(paragraph, [], ref comments);
            if (text.Any(char.IsLetter) && known.Add(text.Trim())) builder.Add(text);
        }
    }

    private static int Level(JsonElement paragraph)
    {
        if (paragraph.Part("style") is not { } style) return 0;
        if (style.Part("head") is { } head && head.Word("kind") == "Outline") return (int)head.Number("level") + 1;
        return (int)style.Number("heading_level");
    }

    private static void AddTable(ExtractionBuilder builder, JsonElement table, ref int comments)
    {
        var rows = table.Each("rows").ToArray();
        var laid = new List<IReadOnlyList<GridCell>>();
        var notes = rows.Select(_ => new List<string>()).ToArray();
        for (var at = 0; at < rows.Length; at++)
        {
            var cells = new List<GridCell>();
            foreach (var cell in rows[at].Each("cells"))
            {
                var words = new List<string>();
                foreach (var paragraph in cell.Each("content")) words.Add(Words(paragraph, notes[at], ref comments));
                cells.Add(new GridCell(string.Join(' ', words), (int)cell.Number("colspan"), (int)cell.Number("rowspan")));
            }

            laid.Add(cells);
        }

        var inside = 0;
        builder.AddTable(laid, after: at =>
        {
            foreach (var note in notes[at]) builder.Add(note);
            foreach (var nested in rows[at].Each("cells").SelectMany(c => c.Each("nested_tables"))) AddTable(builder, nested, ref inside);
        });
        comments += inside;
    }

    private static bool IsSign(string? text) =>
        text is [.. var sign, ' '] && new StringInfo(sign).LengthInTextElements == 1 && !char.IsLetterOrDigit(sign, 0);

    private static string Words(JsonElement paragraph, List<string> notes, ref int comments)
    {
        var text = new StringBuilder();
        var bullet = paragraph.Part("style")?.Part("head")?.Word("kind") == "Bullet";
        foreach (var item in paragraph.Each("content"))
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                if (item.GetString() == "LineBreak") text.Append('\n');
            }
            else if (item.Part("Text") is { } run)
            {
                // The sign in front of a list item comes from the paragraph's shape, not from the text. There is none when the
                // sign is a picture or is not defined: then the first piece is what the author wrote.
                if (!bullet || !IsSign(run.Word("text"))) text.Append(run.Word("text"));
                bullet = false;
            }
            else if (item.Part("Link") is { } link)
            {
                text.Append(link.Word("text"));
            }
            else if (item.Part("Equation") is { } equation)
            {
                text.Append(equation.Word("script"));
            }
            else if (item.Word("Footnote") is { } note)
            {
                notes.Add(note);
            }
            else if (item.Part("Comment") is not null)
            {
                // What a reviewer wrote beside the text is not what the document says.
                comments++;
            }
        }

        return text.ToString();
    }
}
