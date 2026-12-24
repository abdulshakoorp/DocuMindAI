using AngleSharp.Html.Dom;
using DocuMind.Application.Chat;
using Ganss.Xss;
using Markdig;
using Microsoft.AspNetCore.Components;

namespace DocuMind.Web.Services;

/// <summary>
/// Turns model output into safe HTML. Raw HTML in the Markdown is escaped, then the result is passed through an allow-list.
/// Images are not allowed: an image URL built by the model could carry document text to another server.
/// Links to other sites are shown as plain text with their full address, never as something to click: an answer can
/// repeat a link planted in a document, and link text must not be able to hide where it leads.
/// </summary>
public sealed class MarkdownRenderer
{
    private readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseEmphasisExtras().Build();
    private readonly HtmlSanitizer _sanitizer = CreateSanitizer();

    /// <param name="citationAnchor">Prefix of the element ids that valid citation numbers link to.</param>
    public MarkupString Render(string markdown, string? citationAnchor = null, IReadOnlyCollection<int>? citations = null)
    {
        if (citationAnchor != null && citations is { Count: > 0 })
        {
            markdown = CitationParser.ReplaceMarkers(markdown, n => citations.Contains(n) ? $"[\\[{n}\\]](#{citationAnchor}-{n})" : null);
        }
        return new MarkupString(_sanitizer.Sanitize(Markdown.ToHtml(markdown, _pipeline)));
    }

    private static HtmlSanitizer CreateSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        sanitizer.AllowedTags.UnionWith(["p", "br", "hr", "strong", "em", "del", "sub", "sup", "mark", "code", "pre", "blockquote", "ul", "ol", "li",
            "h1", "h2", "h3", "h4", "h5", "h6", "table", "thead", "tbody", "tr", "th", "td", "a"]);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedAttributes.UnionWith(["href", "start"]);
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.UnionWith(["http", "https", "mailto"]);
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedAtRules.Clear();
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IHtmlAnchorElement link)
            {
                if (link.GetAttribute("href")?.StartsWith('#') == true)
                {
                    link.SetAttribute("class", "cite");
                }
                else
                {
                    var (text, address) = (link.TextContent, link.GetAttribute("href") ?? "");
                    e.ReplacementNodes.Add(e.Document.CreateTextNode(address.Length == 0 || text == address ? text : $"{text} ({address})"));
                }
            }
        };
        return sanitizer;
    }
}
