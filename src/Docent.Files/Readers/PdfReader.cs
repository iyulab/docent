using System.Text;
using System.Text.Json;
using Docent.Core;
using Unpdf;

namespace Docent.Readers;

/// <summary>PDF: paragraphs and tables, page by page.</summary>
internal static class PdfReader
{
    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UnpdfDocument.ParseBytes(content);
            using var json = Json.Parse(document.ToJson(false));
            return Read(json.RootElement);
        }
        catch (UnpdfException e)
        {
            return e.Kind is UnpdfErrorKind.Encrypted or UnpdfErrorKind.InvalidPassword
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UnpdfErrorKind.UnsupportedVersion ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of PDF")
                : Extraction.Unreadable(DocumentReason.Damaged, $"it cannot be read as a PDF document ({e.Kind})");
        }
    }

    private static Extraction Read(JsonElement document)
    {
        var builder = new ExtractionBuilder();
        var missing = new List<int>();
        foreach (var page in document.Each("pages"))
        {
            var number = (int)page.Number("number");
            var before = builder.Count;
            foreach (var element in page.Each("elements"))
            {
                switch (element.Word("type"))
                {
                    case "paragraph":
                        builder.Add(Words(element), (int)(element.Part("style")?.Number("heading_level") ?? 0), number);
                        break;
                    case "table":
                        if (element.Word("caption") is { } caption) builder.Add(caption, 0, number);
                        foreach (var row in element.Each("rows")) builder.AddRow(row.Each("cells").Select(c => string.Join(' ', c.Each("content").Select(Words))), number);
                        break;
                }
            }

            // A page with pictures and no words is one whose words nobody read; a blank page misses nothing. Neither does
            // a page whose words were read, but not all of them.
            var silent = builder.Count == before && page.Number("image_op_count") > 0;
            if (silent || page.Number("suppressed_text_runs") > 0 || page.Number("undecodable_content_streams") > 0) missing.Add(number);
        }

        return missing.Count == 0
            ? builder.Build()
            : builder.Build(DocumentReason.Partial, $"{(missing.Count == 1 ? "page" : "pages")} {string.Join(", ", missing.Take(20))}{(missing.Count > 20 ? $" and {missing.Count - 20} more" : "")} could not be read, or not wholly");
    }

    private static string Words(JsonElement paragraph)
    {
        var text = new StringBuilder();
        foreach (var item in paragraph.Each("content"))
            text.Append(item.Word("type") switch { "text" or "link" => item.Word("text"), "line_break" => "\n", _ => "" });
        return text.ToString();
    }
}
