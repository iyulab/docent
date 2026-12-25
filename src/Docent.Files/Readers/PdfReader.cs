using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docent.Core;
using Unpdf;

namespace Docent.Readers;

/// <summary>PDF: paragraphs, tables and lines in a fixed-width font, page by page.</summary>
internal static partial class PdfReader
{
    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UnpdfDocument.ParseBytes(content);

            // The end of a PDF file says where its parts are. When it is gone and parts are lost with it, letters come out
            // as other letters, often without a trace of it; nothing of that may be quoted.
            var quality = document.GetExtractionQuality();
            var incomplete = quality.SkippedObjectCount > 0 || ((quality.SuppressedTextRuns > 0 || quality.UndecodableContentStreams > 0) && !HasEnd(content));
            if (quality.XrefReconstructed && incomplete)
                return Extraction.Unreadable(DocumentReason.Damaged, "parts of the file are missing or broken, so its letters cannot be told");
            // Without a page that the file says it has, the numbers of those after it may be wrong as well.
            if (quality.PagesIncomplete) return Extraction.Unreadable(DocumentReason.Damaged, "pages of the file are missing, so the numbers of the others cannot be told");
            using var json = Json.Parse(document.ToJson(false));
            return Read(json.RootElement, number => IsBlank(document, number));
        }
        catch (UnpdfException e)
        {
            return e.Kind is UnpdfErrorKind.Encrypted or UnpdfErrorKind.InvalidPassword
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : e.Kind == UnpdfErrorKind.UnsupportedVersion ? Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this version of PDF")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a PDF document");
        }
    }

    private static Extraction Read(JsonElement document, Func<int, bool> isBlank)
    {
        var builder = new ExtractionBuilder();
        var (missing, sparse, broke) = (new List<int>(), new List<int>(), new List<int>());
        var count = 0;
        var pictured = new List<int>();
        long hidden = 0;
        foreach (var page in document.Each("pages"))
        {
            var number = (int)page.Number("number");
            count++;
            var before = builder.Count;

            // From a broken part or a broken font come words that are cut off, and letters that were never written. Which ones, nothing says.
            var broken = page.Number("undecodable_content_streams") > 0 || page.Each("damaged_fonts").Any();
            hidden += (long)page.Number("hidden_layer_text_chars");
            var unknown = false;
            foreach (var element in broken ? [] : page.Each("elements"))
            {
                switch (element.Word("type"))
                {
                    case "paragraph":
                        builder.Add(Words(element), (int)(element.Part("style")?.Number("heading_level") ?? 0), number);
                        break;
                    case "table":
                        if (element.Word("caption") is { } caption) builder.Add(caption, 0, number);
                        builder.AddTable(element.Each("rows").Select(r => r.Each("cells").Select(c => new GridCell(string.Join(' ', c.Each("content").Select(Words)), (int)c.Number("colspan"), (int)c.Number("rowspan"))).ToArray()), number);
                        break;
                    case "code" or "raw":
                        builder.Add(element.Word("content") ?? "", 0, number);
                        break;
                    case "image" or "horizontal_rule" or "page_break" or "section_break":
                        break;

                    // The reader has learned to tell something apart that this code does not know. It may hold words.
                    default:
                        unknown = true;
                        break;
                }
            }

            // A page without words that shows something is one whose words nobody read: a scan, or letters drawn as shapes.
            // A blank page misses nothing, and neither does one with only its number, which is left out on purpose.
            var pictures = page.Number("image_op_count") > 0;
            var numbered = page.Number("omitted_page_number_chars") > 0 && !pictures && page.Number("fill_op_count") == 0;
            var silent = builder.Count == before && !numbered && (pictures || !isBlank(number));
            var lost = broken || page.Number("suppressed_text_runs") > 0;
            if (silent || lost || unknown) missing.Add(number);
            else if (IsPicture(page)) pictured.Add(number);
            else if (IsSparse(page)) sparse.Add(number);
            if (lost) broke.Add(number);
        }

        var leftOut = new List<string>();
        if (hidden > 0) leftOut.Add($"it holds {hidden} characters in layers that are turned off, which are left out");

        // What is filled into a form is read where the page paints it. A program that fills one in may leave the painting to whoever opens the file.
        var filled = document.Each("form_fields").Select(f => Filled(f.Part("value"))).Where(v => v.Length > 0).ToList();
        var read = filled.Count == 0 ? "" : Letters(builder.Text);
        var fields = filled.Count(v => !read.Contains(v, StringComparison.Ordinal));
        if (fields > 0) leftOut.Add($"it is a form, and what is filled into {(fields == 1 ? "one of its fields" : $"{fields} of its fields")} is not read");

        var needs = new PageNeeds(count, missing, pictured, sparse, broke, leftOut);
        return Told(builder, needs) with { Needs = needs, Pages = needs.Unseen() };
    }

    /// <summary>The extraction as it is when nobody looks at the pictures of the pages.</summary>
    private static Extraction Told(ExtractionBuilder builder, PageNeeds needs)
    {
        var (missing, pictured, leftOut) = (needs.Missing, needs.Pictured, needs.Others);
        if (builder.Count == 0 && needs.Broken.Count > 0) return Extraction.Unreadable(DocumentReason.Damaged, "its letters cannot be told: its pages are broken, or the fonts do not say what the letters stand for");
        if (builder.Count == 0 && leftOut.Count > 0) return Extraction.Unreadable(DocumentReason.NoText, $"it holds no other text: {string.Join("; ", leftOut)}");
        var details = new List<string>();
        if (missing.Count > 0) details.Add($"{DocumentPages.Name(missing)} could not be read, or not wholly");
        if (pictured.Count > 0) details.Add($"what {DocumentPages.Name(pictured)} {(pictured.Count == 1 ? "shows" : "show")} is mostly a picture, and words that are part of it are not read");
        details.AddRange(leftOut);
        return details.Count == 0 ? builder.Build() : builder.Build(DocumentReason.Partial, string.Join("; ", details));
    }

    /// <summary>The letters of a field's value; none for a box, whose mark is a part of the page.</summary>
    private static string Filled(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.String } word => Letters(word.GetString()!),
        { ValueKind: JsonValueKind.Object } kind => string.Concat(kind.EnumerateObject().Select(p => Filled(p.Value))),
        { ValueKind: JsonValueKind.Array } several => string.Concat(several.EnumerateArray().Select(v => Filled(v))),
        _ => "",
    };

    private static string Letters(string text) => string.Concat(text.Normalize(NormalizationForm.FormC).Where(c => !char.IsWhiteSpace(c)));

    /// <summary>
    /// Whether the file has its end: the last lines of a PDF file say where the table of its parts is, and it is there.
    /// The reader rebuilds that table for some whole files as well, so its word alone does not tell one that was cut short.
    /// </summary>
    internal static bool HasEnd(byte[] content)
    {
        var tail = Encoding.Latin1.GetString(content.AsSpan(Math.Max(0, content.Length - 2048)));
        if (End().Match(tail) is not { Success: true } end
            || !int.TryParse(end.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var table) || table >= content.Length) return false;
        return Table().IsMatch(Encoding.Latin1.GetString(content.AsSpan(table, Math.Min(64, content.Length - table))));
    }

    [GeneratedRegex(@"startxref\s+(\d+)\s+%%EOF\s*$")]
    private static partial Regex End();

    [GeneratedRegex(@"^\s*(?:xref|\d+\s+\d+\s+obj)")]
    private static partial Regex Table();

    /// <summary>
    /// Whether what the page shows is mostly a picture: one covers half of it, or a good part of it with hardly a line of letters beside,
    /// such as a page number and a title. A scanner that read the page lays unseen letters over the picture; then nothing is missing.
    /// What stands typed on such a page does not say whether the picture holds words too.
    /// </summary>
    private static bool IsPicture(JsonElement page) => page.Number("invisible_text_chars") == 0
        && page.Number("image_coverage") >= (page.Number("painted_text_chars") < 50 ? 0.1 : 0.5);

    /// <summary>
    /// Whether the page has less text than a paragraph or two and shows more than that. The words may be in a picture beside it, or drawn
    /// as shapes, such as those of a chart.
    /// </summary>
    private static bool IsSparse(JsonElement page) => page.Number("painted_text_chars") < 200 && page.Number("invisible_text_chars") == 0
        && (page.Number("image_op_count") > 0 || page.Number("fill_op_count") + page.Number("stroke_op_count") >= 10);

    /// <summary>Whether a page is of one color all over. What it is drawn with does not say so: a plain background can take many shapes, a page of letters a single one.</summary>
    private static bool IsBlank(UnpdfDocument document, int page)
    {
        try
        {
            var drawn = document.RenderPage(page, new RenderPageOptions { Dpi = 36 });
            return drawn.Gaps.IsEmpty && Picture.IsPlain(drawn.Png);
        }
        catch (UnpdfException)
        {
            return false;
        }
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
