using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Docent.Readers;

/// <summary>Markdown: the words, without the marks that say how they look.</summary>
internal static partial class MarkdownReader
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseYamlFrontMatter().Build();

    public static Extraction Read(byte[] content)
    {
        if (TextReader.Decode(content) is not { } text) return Extraction.Unreadable(DocumentReason.Damaged, "it is not text in any encoding docent knows (UTF-8, UTF-16, CP949)");
        var builder = new ExtractionBuilder();
        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(text, Pipeline);
            if (Spoken(document, text) is { } kept) document = Markdown.Parse(kept, Pipeline);
        }
        catch (ArgumentException)
        {
            return Extraction.Unreadable(DocumentReason.Unsupported, "its lists or quotations are nested too deeply for docent");
        }

        foreach (var block in document) Add(builder, block, "");
        return builder.Build();
    }

    /// <summary>
    /// The text with a «\» in front of those lines of the form «[name]: word» that no link of the document needs, or null when
    /// there are none. Markdown takes them for the targets of links and shows nothing: a footnote of one word, or «[담당]: 설비팀».
    /// </summary>
    private static string? Spoken(MarkdownDocument document, string text)
    {
        if (document.OfType<LinkReferenceDefinitionGroup>().SelectMany(g => g).OfType<LinkReferenceDefinition>().ToList() is not { Count: > 0 } definitions) return null;
        var needed = document.Descendants<LinkInline>().Select(l => l.Reference).OfType<LinkReferenceDefinition>().ToHashSet();
        var kept = new StringBuilder(text);
        foreach (var definition in definitions.OrderByDescending(d => d.Span.Start))
        {
            // «[//]: #» is how comments are written.
            var isTarget = definition.Url is "#" || (needed.Contains(definition) && definition.Label is not ['^', ..] && definition.Url?.IndexOfAny(['/', '.', '#', ':']) >= 0);
            var at = definition.Span.Start;
            if (!isTarget && at >= 0 && at < text.Length && text[at] == '[') kept.Insert(at, '\\');
        }

        return kept.Length == text.Length ? null : kept.ToString();
    }

    private static void Add(ExtractionBuilder builder, Markdig.Syntax.Block block, string lead)
    {
        switch (block)
        {
            case LinkReferenceDefinitionGroup:
                break;
            case HeadingBlock heading:
                builder.Add(lead + Words(heading.Inline), heading.Level);
                break;
            case Table table:
                foreach (var row in table.OfType<TableRow>()) builder.AddRow(row.OfType<TableCell>().Select(Cell));
                break;
            case HtmlBlock html:
                builder.Add(lead + WordsOf(html.Lines.ToString()));
                break;
            case LeafBlock { Inline: not null } leaf:
                builder.Add(lead + Words(leaf.Inline));
                break;
            case LeafBlock leaf:
                // Code, and the front matter that some documents start with.
                builder.Add(lead + leaf.Lines);
                break;
            case ListBlock list:
                // The number is part of what the author wrote; a bullet only says that this is a list.
                foreach (var item in list.OfType<ListItemBlock>()) AddAll(builder, item, lead + (list.IsOrdered ? $"{item.Order}{list.OrderedDelimiter} " : ""));
                break;
            case ContainerBlock container:
                AddAll(builder, container, lead);
                break;
        }
    }

    private static void AddAll(ExtractionBuilder builder, ContainerBlock container, string lead)
    {
        foreach (var block in container)
        {
            Add(builder, block, lead);
            lead = "";
        }
    }

    private static string Cell(TableCell cell) => string.Join(' ', cell.OfType<LeafBlock>().Select(b => Words(b.Inline)));

    private static string Words(ContainerInline? inlines)
    {
        var text = new StringBuilder();
        foreach (var inline in inlines ?? [])
        {
            text.Append(inline switch
            {
                LiteralInline literal => literal.Content.ToString(),
                CodeInline code => code.Content,
                AutolinkInline link => link.Url,
                HtmlEntityInline entity => entity.Transcoded.ToString(),
                LineBreakInline => "\n",
                HtmlInline html => WordsOf(html.Tag),
                ContainerInline container => Words(container),
                _ => "",
            });
        }

        return text.ToString();
    }

    /// <summary>The words of an HTML block. A tag begins with a letter right after «&lt;», so «5 &lt; 7» is none.</summary>
    private static string WordsOf(string html) => WebUtility.HtmlDecode(Tags().Replace(NoWords().Replace(html, ""), tag =>
        !Elements.Contains(tag.Groups[1].Value) ? tag.Value
        : tag.Groups[1].Value.Equals("br", StringComparison.OrdinalIgnoreCase) ? "\n"
        : WithinWords.Contains(tag.Groups[1].Value) ? "" : " "));

    /// <summary>Elements that may stand in the middle of a word.</summary>
    private static readonly HashSet<string> WithinWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "b", "bdi", "bdo", "big", "cite", "code", "data", "del", "dfn", "em", "font", "i", "ins", "kbd", "mark", "q", "rp", "rt", "ruby", "s", "samp",
        "small", "span", "strike", "strong", "sub", "sup", "time", "tt", "u", "var", "wbr",
    };

    /// <summary>The elements of HTML. Anything else in angle brackets, as in «List&lt;string&gt;», is what the author wrote.</summary>
    private static readonly HashSet<string> Elements = new(WithinWords, StringComparer.OrdinalIgnoreCase)
    {
        "address", "area", "article", "aside", "audio", "base", "blockquote", "body", "br", "button", "canvas", "caption", "center", "col", "colgroup", "datalist", "dd",
        "details", "dialog", "dir", "div", "dl", "dt", "embed", "fieldset", "figcaption", "figure", "footer", "form", "frame", "frameset", "h1", "h2", "h3", "h4", "h5",
        "h6", "head", "header", "hgroup", "hr", "html", "iframe", "img", "input", "label", "legend", "li", "link", "main", "map", "menu", "meta", "meter", "nav",
        "noframes", "noscript", "object", "ol", "optgroup", "option", "output", "p", "param", "picture", "pre", "progress", "script", "section", "select", "slot",
        "source", "style", "summary", "svg", "table", "tbody", "td", "template", "textarea", "tfoot", "th", "thead", "title", "tr", "track", "ul", "video",
    };

    [GeneratedRegex("<!--.*?(?:-->|$)|<(script|style)\\b.*?(?:</\\1\\s*>|$)|<[!?][^>]*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex NoWords();

    [GeneratedRegex("</?([a-z][a-z0-9]*)(?![a-z0-9-])(?:\"[^\"]*\"|'[^']*'|[^'\">])*>", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();
}
