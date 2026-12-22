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

            // The end of a PDF file says where its parts are. When it is gone and parts are lost with it, letters come out
            // as other letters, often without a trace of it; nothing of that may be quoted.
            var quality = document.GetExtractionQuality();
            var incomplete = quality.SkippedObjectCount > 0 || ((quality.SuppressedTextRuns > 0 || quality.UndecodableContentStreams > 0) && !PdfStreams.HaveEnd(content));
            if ((quality.XrefReconstructed && incomplete) || !PdfStreams.AreWhole(content))
                return Extraction.Unreadable(DocumentReason.Damaged, "parts of the file are missing or broken, so its letters cannot be told");
            using var json = Json.Parse(document.ToJson(false));
            return Read(json.RootElement);
        }
        catch (UnpdfException e)
        {
            return e.Kind is UnpdfErrorKind.Encrypted or UnpdfErrorKind.InvalidPassword
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UnpdfErrorKind.UnsupportedVersion ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of PDF")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a PDF document");
        }
    }

    private static Extraction Read(JsonElement document)
    {
        var builder = new ExtractionBuilder();
        var missing = new List<int>();
        var undecoded = false;
        foreach (var page in document.Each("pages"))
        {
            var number = (int)page.Number("number");
            var before = builder.Count;

            // From a broken part come words that are cut off, and letters that were never written. Which ones, nothing says.
            var broken = page.Number("undecodable_content_streams") > 0;
            foreach (var element in broken ? [] : page.Each("elements"))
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
            var lost = broken || page.Number("suppressed_text_runs") > 0;
            if (silent || lost) missing.Add(number);
            undecoded |= lost;
        }

        if (builder.Count == 0 && undecoded) return Extraction.Unreadable(DocumentReason.Damaged, "its letters cannot be told: its pages are broken, or the fonts do not say what the letters stand for");
        return missing.Count == 0
            ? builder.Build()
            : builder.Build(DocumentReason.Partial, $"{(missing.Count == 1 ? "page" : "pages")} {string.Join(", ", missing.Take(20))}{(missing.Count > 20 ? $" and {missing.Count - 20} more" : "")} could not be read, or not wholly");
    }

    /// <summary>The words of a paragraph. The number or sign a list item begins with stands on the page like any other letter, and the reader gives it apart.</summary>
    private static string Words(JsonElement paragraph)
    {
        var text = new StringBuilder();
        if (paragraph.Part("style")?.Part("list_info")?.Word("marker_text") is { Length: > 0 } mark) text.Append(mark).Append(' ');
        foreach (var item in paragraph.Each("content"))
            text.Append(item.Word("type") switch { "text" or "link" => item.Word("text"), "line_break" => "\n", _ => "" });
        return text.ToString();
    }
}
