using System.IO;
using System.Linq;
using Markdig;

namespace DevNotes.Rendering;

/// <summary>
/// Markdig pipeline plus the HTML shell the WebView2 pane is fed with.
/// The CSS is embedded in the assembly and inlined into the template, so the
/// preview needs no file access and no virtual host mapping.
/// </summary>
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

    /// <summary>Renders markdown to a complete HTML document, ready for <c>NavigateToString</c>.</summary>
    public static string Render(string? markdown)
    {
        var source = markdown ?? string.Empty;

        var body = source.Trim().Length == 0
            ? EmptyStateHtml
            : Markdown.ToHtml(source, Pipeline);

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
        return template
            .Replace("__DEVNOTES_CSS__", Css.Value)
            .Replace("__DEVNOTES_BODY__", body);
    }

    private static string LoadCss()
    {
        var assembly = typeof(MarkdownRenderer).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("preview.css", StringComparison.OrdinalIgnoreCase));

        if (resourceName is null)
            throw new InvalidOperationException(
                "Rendering/preview.css is not embedded in the assembly - check the EmbeddedResource item in DevNotes.csproj.");

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}