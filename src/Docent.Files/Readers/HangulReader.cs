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
            foreach (var block in json.RootElement.Each("sections").SelectMany(s => s.Each("content")))
            {
                if (block.Part("Paragraph") is { } paragraph) Add(builder, paragraph);
                else if (block.Part("Table") is { } table) AddTable(builder, table);
            }

            var skipped = json.RootElement.Each("skipped_sections").Count();
            return skipped == 0 ? builder.Build() : builder.Build(DocumentReason.Partial, $"{skipped} {(skipped == 1 ? "section" : "sections")} could not be read");
        }
        catch (UnhwpException e)
        {
            return e.Kind == UnhwpErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UnhwpErrorKind.UnsupportedFormat ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of Hangul's format")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a Hangul document");
        }
    }

    private static void Add(ExtractionBuilder builder, JsonElement paragraph)
    {
        builder.Add(Words(paragraph, out var notes), Level(paragraph));
        foreach (var note in notes) builder.Add(note);
    }

    private static int Level(JsonElement paragraph)
    {
        if (paragraph.Part("style") is not { } style) return 0;
        if (style.Part("head") is { } head && head.Word("kind") == "Outline") return (int)head.Number("level") + 1;
        return (int)style.Number("heading_level");
    }

    private static void AddTable(ExtractionBuilder builder, JsonElement table)
    {
        var rows = table.Each("rows").ToArray();
        builder.AddTable(
            rows.Select(r => r.Each("cells").Select(c => new GridCell(string.Join(' ', c.Each("content").Select(p => Words(p, out _))), (int)c.Number("colspan"), (int)c.Number("rowspan"))).ToArray()),
            after: at =>
            {
                foreach (var nested in rows[at].Each("cells").SelectMany(c => c.Each("nested_tables"))) AddTable(builder, nested);
            });
    }

    private static bool IsSign(string? text) =>
        text is [.. var sign, ' '] && new StringInfo(sign).LengthInTextElements == 1 && !char.IsLetterOrDigit(sign, 0);

    private static string Words(JsonElement paragraph, out List<string> notes)
    {
        notes = [];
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
        }

        return text.ToString();
    }
}
