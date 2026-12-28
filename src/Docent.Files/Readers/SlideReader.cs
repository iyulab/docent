using System.Text.Json;
using Docent.Core;
using Undoc;

namespace Docent.Readers;

/// <summary>PowerPoint presentations, new (PPTX) and old (PPT). Each slide is a page.</summary>
internal static class SlideReader
{
    /// <summary>The area of a wide slide in the units pictures are measured in. What is left out of the count on a narrower one makes no picture larger than it is.</summary>
    private const double Area = 12_192_000.0 * 6_858_000;

    public static Extraction Read(byte[] content)
    {
        try
        {
            using var document = UndocDocument.ParseBytes(content);
            using var json = Json.Parse(document.ToJson(false));
            var format = json.RootElement.Word("format");
            if (format is not ("pptx" or "ppt")) return Extraction.Unreadable(DocumentReason.Damaged, "it is not a PowerPoint presentation, whatever its name says");
            var builder = new ExtractionBuilder();
            var (missing, pictured, sparse, hidden) = (new List<int>(), new List<int>(), new List<int>(), new List<int>());
            var (count, comments, unshown) = (0, 0, 0);
            foreach (var slide in json.RootElement.Each("sections"))
            {
                count++;
                if (slide.Word("visibility") is { } visibility && visibility != "visible")
                {
                    hidden.Add(count);
                    continue;
                }

                // What a reviewer wrote beside the slide is not what it says.
                comments += slide.Each("comments").Count();
                var before = builder.Text.Length;
                var coverage = 0.0;
                var pictures = 0;
                foreach (var block in slide.Each("content"))
                {
                    switch (block.Word("type"))
                    {
                        case "Paragraph":
                            // Only the title stands above the rest; a subtitle is a line of the slide.
                            builder.Add(WordReader.Words(block, ref unshown), block.Word("heading") == "H1" ? 1 : 0, count);
                            break;
                        case "Table":
                            builder.Add(block.Word("caption") ?? "", 0, count); // the title of a chart
                            builder.AddTable(block.Each("rows").Select(r => (IReadOnlyList<GridCell>)[.. r.Each("cells").Select(c => new GridCell(string.Join(' ', c.Each("content").Select(p => WordReader.Words(p, ref unshown))), (int)c.Number("col_span"), (int)c.Number("row_span")))]), count);
                            break;
                        case "Image":
                            // Its alternative text is often a guess of the program that wrote the file, and nobody sees it.
                            pictures++;
                            coverage += block.Number("width") * block.Number("height") / Area;
                            break;
                    }
                }

                var letters = builder.Text[before..].Count(c => !char.IsWhiteSpace(c));

                // Behind a slide's own words it is a decoration as a rule.
                if (slide.Word("background_image") is not null)
                {
                    pictures++;
                    if (letters < 50) coverage = 1;
                }

                foreach (var note in slide.Each("notes")) builder.Add(WordReader.Words(note, ref unshown), 0, count, isNotes: true);
                if (pictures == 0) continue;
                if (letters == 0) missing.Add(count);
                else if (coverage >= (letters < 50 ? 0.1 : 0.5)) pictured.Add(count);
                else if (letters < 200) sparse.Add(count);
            }

            var others = new List<string>();
            if (hidden.Count > 0) others.Add($"{DocumentPages.Name(hidden, true)} {(hidden.Count == 1 ? "is hidden and was" : "are hidden and were")} left out");
            if (unshown > 0) others.Add($"it holds {unshown} characters of hidden text, which are left out");
            if (comments > 0) others.Add($"{comments} {(comments == 1 ? "comment was" : "comments were")} left out");
            return new PageNeeds(count, missing, pictured, sparse, [], others, AreSlides: true, CanBeDrawn: format == "pptx").Told(builder);
        }
        catch (UndocException e)
        {
            return e.Kind == UndocErrorKind.Encrypted
                ? Extraction.Unreadable(DocumentReason.Encrypted, "a password is needed to open it")
                : Extraction.Unreadable(DocumentReason.Damaged, "it cannot be read as a PowerPoint presentation");
        }
    }
}
