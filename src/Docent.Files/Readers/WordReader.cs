using System.Text;
using System.Text.Json;
using Docent.Core;
using Undoc;

namespace Docent.Readers;

/// <summary>Word documents, new (DOCX) and old (DOC).</summary>
internal static class WordReader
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
            foreach (var section in json.RootElement.Each("sections"))
            {
                foreach (var block in section.Each("content")) Add(builder, block);
                foreach (var note in section.Each("notes")) AddNote(builder, note);
            }

            return builder.Build();
        }
        catch (UndocException e)
        {
            return e.Kind == UndocErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UndocErrorKind.UnsupportedFormat && !content.AsSpan().StartsWith(Compound) ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of Word's format")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a Word document");
        }
    }

    private static void Add(ExtractionBuilder builder, JsonElement block)
    {
        switch (block.Word("type"))
        {
            case "Paragraph":
                builder.Add(Words(block), block.Word("heading") is ['H', var level] ? level - '0' : 0);
                break;
            case "Table":
                AddTable(builder, block);
                break;
            case "Note":
                AddNote(builder, block);
                break;
        }
    }

    private static void AddNote(ExtractionBuilder builder, JsonElement note)
    {
        foreach (var block in note.Each("content"))
            if (block.Part("type") is null) builder.Add(Words(block));
            else Add(builder, block);
    }

    private static void AddTable(ExtractionBuilder builder, JsonElement table)
    {
        foreach (var row in table.Each("rows"))
        {
            builder.AddRow(row.Each("cells").Select(c => string.Join(' ', c.Each("content").Select(Words))));
            foreach (var nested in row.Each("cells").SelectMany(c => c.Each("nested_tables"))) AddTable(builder, nested);
        }
    }

    /// <summary>The words of a paragraph, after the number Word counts for it: «제3조» is how others refer to it. A bullet only says that this is a list.</summary>
    private static string Words(JsonElement paragraph)
    {
        var text = new StringBuilder();
        if (paragraph.Part("list_info") is { } list && list.Word("list_type") == "numbered" && list.Word("marker_text") is { Length: > 0 } number) text.Append(number).Append(' ');
        foreach (var run in paragraph.Each("runs"))
        {
            // What the author struck out with tracked changes is not in the document any more.
            if (run.Word("revision") == "deleted") continue;
            text.Append(run.Word("text"));
            if (run.Is("line_break")) text.Append('\n');
        }

        return text.ToString();
    }
}
