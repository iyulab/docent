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
        foreach (var block in Markdown.Parse(text, Pipeline)) Add(builder, block, "");
        return builder.Build();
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
                builder.Add(lead + Tags().Replace(html.Lines.ToString(), ""));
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
                ContainerInline container => Words(container),
                _ => "",
            });
        }

        return text.ToString();
    }

    [GeneratedRegex("<!--.*?-->|<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex Tags();
}
