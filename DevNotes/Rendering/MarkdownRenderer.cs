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
        // Raw HTML in note content must not become live markup inside the WebView.
        // With two trusted authors the risk is near zero, but it costs nothing.
        .DisableHtml()
        .Build();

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

        if (source.Trim().Length == 0)
        {
            body = EmptyStateHtml;
        }
        else
        {
            // Parse once: the HTML and the checkbox-to-line map come from the
            // same tree, so they cannot disagree. Raw HTML is disabled, so every
            // checkbox in the output is a task item, in document order.
            var document = Markdown.Parse(source, Pipeline);
            body = document.ToHtml(Pipeline);

            var tasks = document.Descendants<TaskList>().ToList();
            taskLines = tasks.Select(t => t.Line).ToList();
            done = tasks.Count(t => t.Checked);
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
            </body>
            </html>
            """;

        // Plain string replaces, no regex: note content is not a substitution
        // source, it is only ever a replacement value.
        var html = template
            .Replace("__DEVNOTES_CSS__", Css.Value)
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
                try {
                    hljs.configure({ ignoreUnescapedHTML: true });
                    hljs.highlightAll();
                } catch (e) { /* highlighting is decoration - never fatal */ }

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