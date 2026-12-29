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
        AddSourceLines(document, markdown);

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

    /// <summary>Marks each block with the 1-based source lines it came from, as data-line and data-end.</summary>
    private static void AddSourceLines(MarkdownDocument document, string markdown)
    {
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < markdown.Length; i++)
        {
            if (markdown[i] == '\n' || (markdown[i] == '\r' && (i + 1 == markdown.Length || markdown[i + 1] != '\n')))
                lineStarts.Add(i + 1);
        }

        int LineAt(int position)
        {
            var found = lineStarts.BinarySearch(position);
            return found >= 0 ? found + 1 : ~found;
        }

        foreach (var node in document.Descendants())
        {
            // A document can set these too ({data-line=99}), and browsers use the first of two.
            node.TryGetAttributes()?.Properties?.RemoveAll(p =>
                p.Key.Equals("data-line", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("data-end", StringComparison.OrdinalIgnoreCase));
            if (node is not Block block) continue;

            // Markdig gives an underlined heading the line of the underline, and an unclosed code
            // block only the span of its first line.
            var start = block is HeadingBlock { IsSetext: true } ? LineAt(block.Span.Start) : block.Line + 1;
            var end = LineAt(block.Span.End);
            if (block is CodeBlock { Lines: { Count: > 0 } code }) end = Math.Max(end, code.Lines[code.Count - 1].Line + 1);

            var attributes = block.GetAttributes();
            attributes.AddProperty("data-line", start.ToString());
            attributes.AddProperty("data-end", Math.Max(start, end).ToString());
        }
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
