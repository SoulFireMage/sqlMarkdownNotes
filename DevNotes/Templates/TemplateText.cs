using System.Globalization;
using System.Text.RegularExpressions;

namespace DevNotes.Templates;

/// <summary>
/// Fills in a template's placeholders when it is used. Stored templates keep
/// the placeholders as written, so "{{date}}" is today's date every time.
///
/// <list type="table">
/// <item><term>{{date}}</term><description>2026-12-02</description></item>
/// <item><term>{{time}}</term><description>14:30</description></item>
/// <item><term>{{datetime}}</term><description>2026-12-02 14:30</description></item>
/// <item><term>{{weekday}}</term><description>Wednesday</description></item>
/// <item><term>{{machine}}</term><description>this machine's name</description></item>
/// <item><term>{{cursor}}</term><description>where the caret goes; removed</description></item>
/// </list>
/// Names are case-insensitive and may have spaces inside the braces.
/// Anything else in double braces is left alone.
/// </summary>
public static class TemplateText
{
    public const string PlaceholderHelp =
        "Placeholders filled in when a template is used: {{date}} {{time}} {{datetime}} {{weekday}} {{machine}}, " +
        "and {{cursor}} marks where the caret goes.";

    private static readonly Regex Placeholder = new(@"\{\{\s*(\w+)\s*\}\}", RegexOptions.Compiled);

    /// <returns>The filled-in text, and the caret offset ({{cursor}}, else the end).</returns>
    public static (string Text, int Caret) Expand(string content, DateTime now, string machine)
    {
        const string cursorMark = "\u0001DEVNOTES_CURSOR\u0001";

        var filled = Placeholder.Replace(content ?? string.Empty, m =>
            m.Groups[1].Value.ToLowerInvariant() switch
            {
                "date" => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "time" => now.ToString("HH:mm", CultureInfo.InvariantCulture),
                "datetime" => now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                "weekday" => now.ToString("dddd", CultureInfo.CurrentCulture),
                "machine" => machine,
                "cursor" => cursorMark,
                _ => m.Value
            });

        var caret = filled.IndexOf(cursorMark, StringComparison.Ordinal);
        filled = filled.Replace(cursorMark, string.Empty);
        return (filled, caret < 0 ? filled.Length : caret);
    }
}
