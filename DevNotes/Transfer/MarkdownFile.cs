using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DevNotes.Transfer;

public enum MarkdownFileKind
{
    Note,
    Template
}

/// <summary>What an imported .md file turned out to be.</summary>
/// <param name="Kind">From the DevNotes front matter; null for a plain markdown file.</param>
/// <param name="Name">Note title or template name.</param>
/// <param name="FolderPath">Folder the note was exported from, top level first; empty if none.</param>
/// <param name="Content">The markdown itself, front matter removed.</param>
public sealed record ParsedMarkdownFile(
    MarkdownFileKind? Kind, string Name, IReadOnlyList<string> FolderPath, string Content);

/// <summary>
/// The exported file format: ordinary markdown with a small YAML front matter
/// block saying what it is, so a template exported from one database imports
/// as a template into another, and a note keeps its title and folder:
///
/// <code>
/// ---
/// devnotes: template
/// name: "Sprint to-do"
/// ---
///
/// ## Today ...
/// </code>
///
/// Front matter is the usual convention for metadata in .md files: GitHub,
/// Obsidian and most static-site tools understand it, and Claude reads it as
/// what it is. A file without a <c>devnotes:</c> key is imported as plain
/// markdown, untouched.
/// </summary>
public static class MarkdownFile
{
    public const string FolderSeparator = " / ";

    public static string ForTemplate(string name, string content) =>
        Compose(content, ("devnotes", "template"), ("name", Quote(name)));

    public static string ForNote(string title, string? folderPath, DateTime? editedUtc, string? editedOn, string content)
    {
        var fields = new List<(string, string)> { ("devnotes", "note"), ("title", Quote(title)) };
        if (!string.IsNullOrWhiteSpace(folderPath)) fields.Add(("folder", Quote(folderPath)));
        if (editedUtc is { } edited)
            fields.Add(("edited", DateTime.SpecifyKind(edited, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(editedOn)) fields.Add(("edited-on", Quote(editedOn)));
        return Compose(content, fields.ToArray());
    }

    private static string Compose(string content, params (string Key, string Value)[] fields)
    {
        content ??= string.Empty;
        var nl = content.Contains("\r\n") || !content.Contains('\n') ? "\r\n" : "\n";

        var builder = new StringBuilder();
        builder.Append("---").Append(nl);
        foreach (var (key, value) in fields) builder.Append(key).Append(": ").Append(value).Append(nl);
        builder.Append("---").Append(nl).Append(nl);
        // The content exactly as stored - no newline added - so an export and
        // re-import gives back the same text, byte for byte.
        builder.Append(content);
        return builder.ToString();
    }

    private static string Quote(string value) =>
        "\"" + (value ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static readonly Regex FieldPattern = new(@"^([A-Za-z][\w-]*)\s*:\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex H1Pattern = new(@"^\s{0,3}#\s+(.+?)\s*#*\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// Reads a file's text. With DevNotes front matter, the kind, name and folder
    /// come from it and it is stripped. Without, the whole text is the content
    /// and the name is the first "# heading", else the file name.
    /// </summary>
    public static ParsedMarkdownFile Parse(string text, string fileName)
    {
        text ??= string.Empty;
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];

        var fallbackName = FallbackName(text, fileName);
        var fields = ReadFrontMatter(text, out var bodyStart);

        if (fields is null || !fields.TryGetValue("devnotes", out var kindText))
            return new ParsedMarkdownFile(null, fallbackName, Array.Empty<string>(), text);

        var kind = kindText.Equals("template", StringComparison.OrdinalIgnoreCase)
            ? MarkdownFileKind.Template
            : MarkdownFileKind.Note;

        var body = text[bodyStart..];

        var name = kind == MarkdownFileKind.Template
            ? fields.GetValueOrDefault("name")
            : fields.GetValueOrDefault("title");
        if (string.IsNullOrWhiteSpace(name)) name = FallbackName(body, fileName);

        var folder = fields.GetValueOrDefault("folder") ?? string.Empty;
        var path = folder.Split(FolderSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new ParsedMarkdownFile(kind, name.Trim(), path, body);
    }

    /// <summary>
    /// The key/value pairs of a leading "---" block, or null if there is none.
    /// <paramref name="bodyStart"/> is where the content starts (one blank line
    /// after the closing "---" is treated as part of the block).
    /// </summary>
    private static Dictionary<string, string>? ReadFrontMatter(string text, out int bodyStart)
    {
        bodyStart = 0;
        var lines = new List<(string Line, int Next)>();
        var pos = 0;
        while (pos < text.Length && lines.Count < 60)
        {
            var lf = text.IndexOf('\n', pos);
            var end = lf < 0 ? text.Length : lf;
            lines.Add((text[pos..end].TrimEnd('\r'), lf < 0 ? text.Length : lf + 1));
            pos = lf < 0 ? text.Length : lf + 1;
        }

        if (lines.Count < 2 || lines[0].Line.Trim() != "---") return null;

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i].Line;
            if (line.Trim() is "---" or "...")
            {
                bodyStart = lines[i].Next;
                if (i + 1 < lines.Count && lines[i + 1].Line.Trim().Length == 0)
                    bodyStart = lines[i + 1].Next;
                return fields;
            }

            var m = FieldPattern.Match(line);
            if (m.Success) fields[m.Groups[1].Value] = Unquote(m.Groups[2].Value.Trim());
        }

        return null;   // never closed - not front matter after all
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var builder = new StringBuilder();
            for (var i = 1; i < value.Length - 1; i++)
            {
                if (value[i] == '\\' && i + 1 < value.Length - 1) i++;
                builder.Append(value[i]);
            }
            return builder.ToString();
        }

        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");

        return value;
    }

    private static string FallbackName(string text, string fileName)
    {
        var heading = H1Pattern.Match(text);
        if (heading.Success) return heading.Groups[1].Value.Trim();
        return Path.GetFileNameWithoutExtension(fileName);
    }

    /// <summary>A file name made from a title: invalid characters replaced, kept to a sensible length.</summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd();
        return cleaned.Length == 0 ? "untitled" : cleaned;
    }

    /// <summary>"name.md", or "name (2).md" and so on if that already exists in the directory.</summary>
    public static string UniquePath(string directory, string baseName, string extension = ".md")
    {
        var path = Path.Combine(directory, baseName + extension);
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++)
            path = Path.Combine(directory, $"{baseName} ({n}){extension}");
        return path;
    }

    /// <summary>UTF-8 without a byte-order mark - what git, editors and Claude all expect of .md.</summary>
    public static readonly Encoding FileEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
