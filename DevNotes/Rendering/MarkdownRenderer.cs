using System.IO;
using System.Linq;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;

namespace DevNotes.Rendering;

/// <summary>
/// Markdig pipeline plus the HTML shell the WebView2 pane is fed with.
///
/// Two delivery routes, for two different reasons:
/// <list type="bullet">
/// <item>Styling is <b>inlined</b> into the template, so the preview needs no file
/// access and no virtual host mapping.</item>
/// <item>The syntax highlighter is <b>injected</b> with
/// <c>AddScriptToExecuteOnDocumentCreatedAsync</c> instead, because minified
/// JavaScript contains the literal sequences <c>&lt;!--</c> and <c>&lt;script</c>,
/// which can derail the HTML parser if placed inside an inline script block.
/// Injecting it also avoids re-sending 130 KB on every debounced re-render.</item>
/// </list>
/// </summary>
/// <summary>
/// A rendered preview plus where its task checkboxes came from:
/// <see cref="TaskLines"/>[i] is the 0-based source line of the i-th checkbox in
/// the HTML, which is how a click in the preview finds the line to change.
/// </summary>
public sealed record RenderResult(string Html, IReadOnlyList<int> TaskLines, int TasksDone, int TasksTotal);

public static class MarkdownRenderer
{
    private const string EmptyStateHtml = "<p class=\"devnotes-empty\">This note is empty.</p>";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        // Raw HTML in note content must not become live markup inside the WebView:
        // only bare formatting tags (<ul>, <li>, <br>, <b>...) render, as GitHub
        // does in table cells; anything else shows as text. See SafeHtml.
        .Use<SafeHtmlExtension>()
        // A leading "---" block is metadata, shown as a property card (FrontMatter.cs).
        // Must come after UseYamlFrontMatter, whose renderer it replaces.
        .UseYamlFrontMatter()
        .Use<FrontMatterCardExtension>()
        .Build();

    /// <summary>
    /// The WebView2 virtual host the preview loads large vendored scripts from
    /// (mapped to <see cref="AssetFolder"/>). A reserved ".example" name, so it
    /// can never be a real site.
    /// </summary>
    public const string AssetHost = "devnotes-assets.example";

    /// <summary>Where the vendored assets sit: Rendering\vendor next to the exe.</summary>
    public static string AssetFolder => Path.Combine(AppContext.BaseDirectory, "Rendering", "vendor");

    private const string MermaidScriptTag =
        "<script src=\"https://" + AssetHost + "/mermaid.min.js\"></script>";

    private static readonly Lazy<string> Css = new(LoadCss, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<string> Script = new(LoadScript, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// The highlighter plus its start-up hook, for
    /// <c>CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync</c>. Runs on every
    /// document the preview navigates to, before it is parsed.
    /// </summary>
    public static string PreviewScript => Script.Value;

    /// <summary>
    /// To-do progress: (ticked, total) task items. Counted from Markdig's own
    /// parse, so a "- [ ]" inside a code block is not a task, exactly as the
    /// preview shows it.
    /// </summary>
    public static (int Done, int Total) CountTasks(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return (0, 0);

        var tasks = Markdown.Parse(markdown, Pipeline).Descendants<TaskList>().ToList();
        return (tasks.Count(t => t.Checked), tasks.Count);
    }

    /// <summary>Renders markdown to a complete HTML document, ready for <c>NavigateToString</c>.</summary>
    public static RenderResult Render(string? markdown)
    {
        var source = markdown ?? string.Empty;

        string body;
        IReadOnlyList<int> taskLines = Array.Empty<int>();
        var done = 0;
        var hasDiagram = false;

        if (source.Trim().Length == 0)
        {
            body = EmptyStateHtml;
        }
        else
        {
            // Parse once: the HTML and the checkbox-to-line map come from the
            // same tree, so they cannot disagree. SafeHtml never lets <input> through, so every
            // checkbox in the output is a task item, in document order.
            var document = Markdown.Parse(source, Pipeline);
            body = document.ToHtml(Pipeline);

            var tasks = document.Descendants<TaskList>().ToList();
            taskLines = tasks.Select(t => t.Line).ToList();
            done = tasks.Count(t => t.Checked);

            // Mermaid is only loaded by a note that has a diagram in it.
            hasDiagram = document.Descendants<FencedCodeBlock>()
                .Any(b => string.Equals(b.Info?.Trim(), "mermaid", StringComparison.OrdinalIgnoreCase));
        }

        var template = """
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8" />
            <meta http-equiv="X-UA-Compatible" content="IE=edge" />
            <style>
            __DEVNOTES_CSS__
            </style>
            </head>
            <body>
            __DEVNOTES_BODY__
            __DEVNOTES_SCRIPTS__
            </body>
            </html>
            """;

        // Plain string replaces, no regex: note content is not a substitution
        // source, it is only ever a replacement value.
        var html = template
            .Replace("__DEVNOTES_CSS__", Css.Value)
            // Before the body: note text must never be scanned for placeholders.
            .Replace("__DEVNOTES_SCRIPTS__", hasDiagram ? MermaidScriptTag : string.Empty)
            .Replace("__DEVNOTES_BODY__", body);

        return new RenderResult(html, taskLines, done, taskLines.Count);
    }

    /// <summary>
    /// The highlighter bundle, the extra PowerShell grammar (it is not in the
    /// common build), and the call that paints the code blocks once the document
    /// has been parsed.
    /// </summary>
    private static string LoadScript()
    {
        var highlighter = LoadEmbeddedText("highlight.min.js")
                          + "\n"
                          + LoadEmbeddedText("highlight-powershell.min.js");

        // Fenced blocks Markdig tagged with class="language-*" are highlighted by
        // name; anything else falls back to auto-detection. Wrapped so that a
        // highlighter failure can never take the preview down with it.
        const string boot = """

            document.addEventListener('DOMContentLoaded', function () {
                // Mermaid diagrams (only when the host added the mermaid script,
                // i.e. the note has a ```mermaid block). Each block becomes a
                // <pre class="mermaid"> holding the diagram text - whichever form
                // Markdig wrote it in - so the highlighter leaves it alone.
                var diagrams = false;
                try {
                    if (window.mermaid) {
                        document.querySelectorAll('pre > code.language-mermaid, div.mermaid, pre.mermaid').forEach(function (el) {
                            var holder = el.tagName === 'CODE' ? el.parentNode : el;
                            var pre = document.createElement('pre');
                            pre.className = 'mermaid';
                            pre.textContent = el.textContent;
                            holder.parentNode.replaceChild(pre, holder);
                            diagrams = true;
                        });
                    }
                } catch (e) { diagrams = false; }

                try {
                    hljs.configure({ ignoreUnescapedHTML: true });
                    hljs.highlightAll();
                } catch (e) { /* highlighting is decoration - never fatal */ }

                if (diagrams) {
                    try {
                        // 'strict': labels cannot carry script or click handlers.
                        mermaid.initialize({ startOnLoad: false, securityLevel: 'strict', theme: 'default' });
                        mermaid.run({ querySelector: 'pre.mermaid', suppressErrors: true }).then(function () {
                            document.documentElement.setAttribute('data-diagrams', 'done');
                            // Diagrams grow the page after the host restored the
                            // scroll position; restore it again now they are drawn.
                            if (window.__devnotesScrollTop) window.scrollTo(0, window.__devnotesScrollTop);
                        });
                    } catch (e) { /* a broken diagram must not take the preview down */ }
                }

                // Task checkboxes are clickable. The click is not applied here:
                // the host flips "[ ]"/"[x]" in the markdown and re-renders, so
                // the source stays the single truth. The index is the box's
                // position in the document, matched to RenderResult.TaskLines.
                try {
                    var boxes = document.querySelectorAll('input[type=checkbox]');
                    boxes.forEach(function (box, index) {
                        box.disabled = false;
                        box.style.cursor = 'pointer';
                        box.title = 'Click to tick or untick (then save)';
                        box.addEventListener('click', function (e) {
                            e.preventDefault();
                            if (window.chrome && window.chrome.webview)
                                window.chrome.webview.postMessage({ kind: 'task', index: index });
                        });
                    });
                } catch (e) { /* never fatal */ }
            });

            // Links never navigate the preview itself (that would replace the
            // note with a blank or foreign page). In-page "#anchors" scroll
            // here; anything else goes to the host as written - relative paths
            // included - which opens .md files and web links.
            document.addEventListener('click', function (e) {
                try {
                    var link = e.target && e.target.closest ? e.target.closest('a[href]') : null;
                    if (!link) return;
                    var href = link.getAttribute('href') || '';
                    e.preventDefault();
                    if (href.charAt(0) === '#') {
                        var target = document.getElementById(decodeURIComponent(href.slice(1)));
                        if (target) target.scrollIntoView();
                        return;
                    }
                    if (href && window.chrome && window.chrome.webview)
                        window.chrome.webview.postMessage({ kind: 'link', href: href });
                } catch (err) { /* never fatal */ }
            }, true);

            // Find in note, called by the host's find bar. Highlights every
            // match with the CSS Custom Highlight API - the page's DOM is never
            // touched, so links, checkboxes and diagrams keep working - and
            // marks the current one. Matches may span elements ("**bold** text").
            // step: +1 / -1 to move, 0 to stay; a new query starts at the first.
            window.__devnotesFind = function (query, matchCase, step, reveal) {
                var st = window.__devnotesFindState || (window.__devnotesFindState = { key: null, index: -1 });
                try {
                    var hl = window.CSS && CSS.highlights;
                    if (hl) { hl.delete('devnotes-find'); hl.delete('devnotes-find-current'); }
                    if (!query || !document.body) { st.key = null; st.index = -1; return { count: 0, index: -1 }; }

                    var nodes = [], starts = [], text = '';
                    var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, {
                        acceptNode: function (n) {
                            var tag = n.parentNode ? n.parentNode.nodeName.toLowerCase() : 'script';
                            return tag === 'script' || tag === 'style' ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT;
                        }
                    });
                    for (var n = walker.nextNode(); n; n = walker.nextNode()) {
                        nodes.push(n); starts.push(text.length); text += n.nodeValue;
                    }
                    function locate(pos) {
                        var lo = 0, hi = nodes.length - 1;
                        while (lo < hi) { var mid = (lo + hi + 1) >> 1; if (starts[mid] <= pos) lo = mid; else hi = mid - 1; }
                        return lo;
                    }

                    var hay = matchCase ? text : text.toLowerCase();
                    var needle = matchCase ? query : query.toLowerCase();
                    var ranges = [];
                    for (var i = hay.indexOf(needle); i >= 0 && ranges.length < 5000; i = hay.indexOf(needle, i + needle.length)) {
                        var a = locate(i), b = locate(i + needle.length - 1);
                        var r = document.createRange();
                        r.setStart(nodes[a], Math.min(i - starts[a], nodes[a].length));
                        r.setEnd(nodes[b], Math.min(i + needle.length - starts[b], nodes[b].length));
                        ranges.push(r);
                    }

                    var count = ranges.length, key = query + '\u0001' + matchCase;
                    if (count === 0) st.index = -1;
                    else if (key !== st.key) st.index = 0;
                    else if (step) st.index = st.index < 0 ? (step > 0 ? 0 : count - 1) : ((st.index + step) % count + count) % count;
                    else st.index = Math.min(Math.max(st.index, 0), count - 1);
                    st.key = key;

                    if (hl && window.Highlight && count) {
                        hl.set('devnotes-find', new Highlight(...ranges));
                        var current = new Highlight(ranges[st.index]);
                        current.priority = 1;
                        hl.set('devnotes-find-current', current);
                    }
                    if (reveal && st.index >= 0) {
                        var rect = ranges[st.index].getBoundingClientRect();
                        if (rect.top < 40 || rect.bottom > window.innerHeight - 40)
                            window.scrollTo(0, window.scrollY + rect.top - window.innerHeight / 3);
                    }
                    return { count: count, index: st.index };
                } catch (e) {
                    return { count: 0, index: -1 };
                }
            };

            // The mouse's back / forward buttons. Left alone, the browser would
            // walk its own history of rendered previews - stale pages the host
            // no longer controls. Instead they mean DevNotes' Back / Forward.
            document.addEventListener('mousedown', function (e) {
                if (e.button === 3 || e.button === 4) e.preventDefault();
            }, true);
            document.addEventListener('mouseup', function (e) {
                if (e.button !== 3 && e.button !== 4) return;
                e.preventDefault();
                if (window.chrome && window.chrome.webview)
                    window.chrome.webview.postMessage({ kind: 'nav', dir: e.button === 3 ? 'back' : 'forward' });
            }, true);
            """;

        return highlighter + boot;
    }

    /// <summary>
    /// The syntax theme, then preview.css. Order matters: the theme styles the
    /// code wrapper itself (white background, 1em padding) and preview.css has
    /// the last word on it, so the app's own code-block look is preserved and
    /// only the token colours come from the theme.
    /// </summary>
    private static string LoadCss() =>
        "/* highlight.js theme */\n"
        + LoadEmbeddedText("highlight-theme.css")
        + "\n\n/* DevNotes styling - inlined last so it wins over the theme */\n"
        + LoadEmbeddedText("preview.css");

    private static string LoadEmbeddedText(string fileNameSuffix)
    {
        var assembly = typeof(MarkdownRenderer).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileNameSuffix, StringComparison.OrdinalIgnoreCase));

        if (resourceName is null)
            throw new InvalidOperationException(
                $"Rendering/{fileNameSuffix} is not embedded in the assembly - check the EmbeddedResource items in DevNotes.csproj.");

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}