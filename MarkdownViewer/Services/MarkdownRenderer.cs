using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Markdig.Extensions.Mathematics;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdownViewer.Models;

namespace MarkdownViewer.Services;

/// <summary>
/// Wraps Markdig with the pipeline used across the app (GFM tables, task lists, footnotes,
/// auto-identified headings, math, emoji, and fenced-block-to-div diagrams for Mermaid).
/// Also extracts a heading outline for the client-side table of contents and a rough word count.
/// </summary>
public class MarkdownRenderer
{
    private readonly MarkdownPipeline _pipeline;

    public MarkdownRenderer()
    {
        _pipeline = new MarkdownPipelineBuilder()
            // Heading ids as GitHub generates them, so "#section" links work, including non-Latin headings.
            // Must come before UseAdvancedExtensions: the first registration wins.
            .UseAutoIdentifiers(AutoIdentifierOptions.GitHub | AutoIdentifierOptions.AutoLink)
            .UseAdvancedExtensions()   // tables, footnotes, task lists, math, mermaid diagrams, etc.
            .UseEmojiAndSmiley()       // :smile: -> 😄
            .UseYamlFrontMatter()      // parse (and hide) YAML front matter blocks
            .Build();
    }

    public (string Html, List<Heading> Headings, int WordCount) Render(string markdown)
    {
        markdown ??= "";
        var document = Markdown.Parse(markdown, _pipeline);

        var headings = new List<Heading>();
        foreach (var node in document.Descendants().OfType<HeadingBlock>())
        {
            if (node.GetAttributes().Id is { Length: > 0 } id)
                headings.Add(new Heading(id, ExtractText(node), node.Level));
        }

        var html = document.ToHtml(_pipeline);
        var wordCount = CountWords(markdown);

        return (html, headings, wordCount);
    }

    private static string ExtractText(HeadingBlock heading)
    {
        if (heading.Inline is null) return "";
        var sb = new System.Text.StringBuilder();
        AppendInlineText(heading.Inline, sb);
        return sb.ToString();
    }

    private static void AppendInlineText(ContainerInline container, System.Text.StringBuilder sb)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    sb.Append(lit.Content.ToString());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
                case HtmlEntityInline entity:
                    sb.Append(entity.Transcoded.ToString());
                    break;
                case AutolinkInline link:
                    sb.Append(link.Url);
                    break;
                case MathInline math:
                    sb.Append(math.Content.ToString());
                    break;
                case LineBreakInline:
                    sb.Append(' ');
                    break;
                case ContainerInline nested:
                    AppendInlineText(nested, sb);
                    break;
            }
        }
    }

    private static int CountWords(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return 0;
        return markdown.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
