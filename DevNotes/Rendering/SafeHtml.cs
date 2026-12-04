using System.Net;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace DevNotes.Rendering;

/// <summary>
/// GitHub-style inline HTML, minus anything that could act. Markdown written for
/// GitHub often puts <c>&lt;ul&gt;&lt;li&gt;</c> or <c>&lt;br&gt;</c> in table
/// cells; those render. Everything else is shown as literal text: only bare tags
/// from a short formatting list survive - no attributes at all, so no
/// <c>onclick</c>, <c>style</c>, <c>href</c> or <c>src</c> - and never
/// <c>&lt;script&gt;</c>, <c>&lt;input&gt;</c>, <c>&lt;img&gt;</c> or <c>&lt;a&gt;</c>.
/// HTML comments are hidden, as on GitHub.
/// </summary>
internal static class SafeHtml
{
    private const string Tags =
        "ul|ol|li|br|hr|p|b|strong|i|em|u|s|del|ins|mark|sub|sup|small|kbd|code|pre|blockquote|dl|dt|dd|details|summary";

    // Matched against already-escaped text, so whatever is not an allowed bare
    // tag stays escaped. "<br/>" and "<br />" are accepted and written as "<br>".
    private static readonly Regex AllowedTag = new(
        @"&lt;(/?)(" + Tags + @")\s*/?&gt;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Comment = new(
        @"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Sanitize(string raw) =>
        AllowedTag.Replace(
            WebUtility.HtmlEncode(Comment.Replace(raw, string.Empty)),
            m => "<" + m.Groups[1].Value + m.Groups[2].Value.ToLowerInvariant() + ">");

    public static bool IsComment(string raw) =>
        raw.StartsWith("<!--", StringComparison.Ordinal);
}

/// <summary>Plugs <see cref="SafeHtml"/> into Markdig's HTML renderer.</summary>
internal sealed class SafeHtmlExtension : IMarkdownExtension
{
    public void Setup(MarkdownPipelineBuilder pipeline) { }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
        if (renderer is not HtmlRenderer html) return;
        html.ObjectRenderers.ReplaceOrAdd<HtmlInlineRenderer>(new SafeHtmlInlineRenderer());
        html.ObjectRenderers.ReplaceOrAdd<HtmlBlockRenderer>(new SafeHtmlBlockRenderer());
    }

    private sealed class SafeHtmlInlineRenderer : HtmlObjectRenderer<HtmlInline>
    {
        protected override void Write(HtmlRenderer renderer, HtmlInline obj)
        {
            var tag = obj.Tag ?? string.Empty;
            if (SafeHtml.IsComment(tag)) return;
            renderer.Write(SafeHtml.Sanitize(tag));
        }
    }

    private sealed class SafeHtmlBlockRenderer : HtmlObjectRenderer<HtmlBlock>
    {
        protected override void Write(HtmlRenderer renderer, HtmlBlock obj)
        {
            var raw = obj.Lines.ToString();
            var safe = SafeHtml.Sanitize(raw);
            if (safe.Trim().Length == 0) return; // a comment, or nothing

            renderer.EnsureLine();
            // Only allowed tags in it: render as the HTML it is. Otherwise some of
            // it is now literal text - show it as a paragraph, line breaks kept.
            if (!safe.Contains("&lt;", StringComparison.Ordinal))
                renderer.Write(safe);
            else
                renderer.Write("<p>").Write(safe.TrimEnd().Replace("\n", "<br>\n")).Write("</p>");
            renderer.EnsureLine();
        }
    }
}
