using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Yaml;
using Markdig.Renderers;
using Markdig.Renderers.Html;

namespace DevNotes.Rendering;

/// <summary>
/// A <c>---</c> block at the very top of a note (YAML front matter, as in the
/// KAT docs) is shown as a small property card - "Object: KAT.CreateKPIMaster",
/// "Status: Live" - instead of being read as markdown, where the closing
/// <c>---</c> turns the whole block into one huge heading.
///
/// Only the preview changes; the source, exports and Copy for Claude keep the
/// block exactly as written. Simple "key: value" lines and lists are laid out;
/// anything fancier (nested maps, multi-line strings) is shown as-is in a
/// monospace box, so nothing is ever lost.
/// </summary>
internal sealed class FrontMatterCardExtension : IMarkdownExtension
{
    public void Setup(MarkdownPipelineBuilder pipeline) { }

    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
        if (renderer is HtmlRenderer html)
            html.ObjectRenderers.ReplaceOrAdd<YamlFrontMatterHtmlRenderer>(new FrontMatterCardRenderer());
    }

    private sealed class FrontMatterCardRenderer : HtmlObjectRenderer<YamlFrontMatterBlock>
    {
        protected override void Write(HtmlRenderer renderer, YamlFrontMatterBlock obj)
        {
            var lines = new List<string>();
            for (var i = 0; i < obj.Lines.Count; i++)
                lines.Add(obj.Lines.Lines[i].Slice.ToString());

            renderer.EnsureLine();
            renderer.Write(FrontMatterCard.ToHtml(lines));
            renderer.EnsureLine();
        }
    }
}

internal static class FrontMatterCard
{
    private static readonly Regex KeyLine = new(@"^([A-Za-z0-9_][\w .-]*?)\s*:(?:\s+(.*))?$", RegexOptions.CultureInvariant);
    private static readonly Regex ListItem = new(@"^\s*-\s+(.*)$", RegexOptions.CultureInvariant);

    public static string ToHtml(IReadOnlyList<string> rawLines)
    {
        // The fences may or may not be part of the block's lines.
        var lines = rawLines.Select(l => l.TrimEnd()).ToList();
        if (lines.Count > 0 && lines[0] == "---") lines.RemoveAt(0);
        if (lines.Count > 0 && lines[^1] is "---" or "...") lines.RemoveAt(lines.Count - 1);

        var entries = Parse(lines);
        if (entries is null || entries.Count == 0)
        {
            var raw = string.Join("\n", lines).Trim();
            return raw.Length == 0
                ? string.Empty
                : $"<pre class=\"devnotes-meta-raw\">{WebUtility.HtmlEncode(raw)}</pre>";
        }

        var html = new StringBuilder("<div class=\"devnotes-meta\"><table>");
        foreach (var (key, values) in entries)
        {
            html.Append("<tr><th>").Append(WebUtility.HtmlEncode(Label(key))).Append("</th><td>");
            if (values.Count == 0)
                html.Append("<span class=\"devnotes-meta-empty\">-</span>");
            else if (values.Count == 1)
                html.Append(WebUtility.HtmlEncode(values[0]));
            else
                foreach (var v in values)
                    html.Append("<span class=\"devnotes-meta-chip\">").Append(WebUtility.HtmlEncode(v)).Append("</span>");
            html.Append("</td></tr>");
        }
        return html.Append("</table></div>").ToString();
    }

    /// <summary>
    /// key: value, key: [a, b], or key: followed by "- item" lines. Null when
    /// the block is anything else, so the caller shows it raw.
    /// </summary>
    private static List<(string Key, List<string> Values)>? Parse(List<string> lines)
    {
        var entries = new List<(string Key, List<string> Values)>();
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) continue;

            if (KeyLine.Match(line) is { Success: true } key && !char.IsWhiteSpace(line[0]))
            {
                var value = key.Groups[2].Value.Trim();
                var values = new List<string>();
                if (value.StartsWith('[') && value.EndsWith(']'))
                    values.AddRange(value[1..^1].Split(',').Select(Unquote).Where(v => v.Length > 0));
                else if (value is "|" or ">" or "|-" or ">-")
                    return null; // multi-line string: show raw
                else if (value.Length > 0)
                    values.Add(Unquote(value));
                entries.Add((key.Groups[1].Value, values));
            }
            else if (ListItem.Match(line) is { Success: true } item && entries.Count > 0)
            {
                entries[^1].Values.Add(Unquote(item.Groups[1].Value));
            }
            else
            {
                return null; // nested maps and the like
            }
        }
        return entries;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
            value = value[1..^1];
        return value;
    }

    /// <summary>"created_by" -> "Created by".</summary>
    private static string Label(string key)
    {
        var text = key.Replace('_', ' ').Trim();
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
