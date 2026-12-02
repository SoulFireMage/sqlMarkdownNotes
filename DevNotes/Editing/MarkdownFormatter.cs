using System.Text;
using System.Text.RegularExpressions;

namespace DevNotes.Editing;

/// <summary>
/// One edit to apply to the editor: replace <see cref="Length"/> characters at
/// <see cref="Start"/> with <see cref="Replacement"/>, then select
/// <see cref="SelectionStart"/> / <see cref="SelectionLength"/>.
/// </summary>
public readonly record struct TextEdit(
    int Start, int Length, string Replacement, int SelectionStart, int SelectionLength);

/// <summary>The kind of block a line is, as far as the formatting toolbar is concerned.</summary>
public enum BlockKind
{
    Paragraph,
    Heading1,
    Heading2,
    Heading3,
    Heading4,
    Heading5,
    Heading6,
    Bullet,
    Numbered,
    Task
}

/// <summary>
/// The formatting toolbar's markdown operations, as pure functions over the
/// editor text and selection. Nothing here touches WPF, so every operation can
/// be checked without a window.
///
/// Each operation returns a single <see cref="TextEdit"/> rather than a new
/// document, so the editor can apply it as one replacement - which keeps it a
/// single step on the undo stack and leaves the rest of the text (and the
/// caret's surroundings) alone.
///
/// Inline operations toggle: bold on bold text removes it. Line operations
/// (headings, lists, quote) apply to every line the selection touches and
/// toggle off when every line already has that format.
/// </summary>
public static partial class MarkdownFormatter
{
    // ---------------------------------------------------------------------
    // Inline: bold, italic, strikethrough, inline code
    // ---------------------------------------------------------------------

    public static TextEdit ToggleBold(string text, int start, int length) =>
        ToggleInline(text, start, length, "**");

    public static TextEdit ToggleItalic(string text, int start, int length) =>
        ToggleInline(text, start, length, "*");

    public static TextEdit ToggleStrikethrough(string text, int start, int length) =>
        ToggleInline(text, start, length, "~~");

    public static TextEdit ToggleInlineCode(string text, int start, int length) =>
        ToggleInline(text, start, length, "`");

    private static TextEdit ToggleInline(string text, int start, int length, string marker)
    {
        (start, length) = Clamp(text, start, length);

        if (length == 0)
        {
            // Caret inside a word: format the word, as word processors do.
            var (wordStart, wordEnd) = WordAt(text, start);
            if (wordEnd > wordStart)
            {
                start = wordStart;
                length = wordEnd - wordStart;
            }
            else
            {
                // Caret between an empty pair that was just inserted: take it out again.
                if (IsPresent(marker, Math.Min(RunBefore(text, start, marker[0]), RunAfter(text, start, marker[0]))))
                {
                    var n = marker.Length;
                    return new TextEdit(start - n, 2 * n, string.Empty, start - n, 0);
                }

                // Nothing to wrap: insert the pair and put the caret between.
                return new TextEdit(start, 0, marker + marker, start + marker.Length, 0);
            }
        }

        if (text.AsSpan(start, length).IndexOf('\n') >= 0)
            return ToggleInlinePerLine(text, start, length, marker);

        // "**foo **" does not render as bold in CommonMark - the closing marker
        // may not follow whitespace - so the selection's own edge whitespace is
        // left outside the markers.
        while (length > 0 && char.IsWhiteSpace(text[start])) { start++; length--; }
        while (length > 0 && char.IsWhiteSpace(text[start + length - 1])) length--;
        if (length == 0) return new TextEdit(start, 0, marker + marker, start + marker.Length, 0);

        var selected = text.Substring(start, length);
        var len = marker.Length;

        // The markers are inside the selection: "**foo**" selected.
        if (IsWrappedInside(selected, marker))
        {
            var inner = selected[len..^len];
            return new TextEdit(start, length, inner, start, inner.Length);
        }

        // The markers sit just outside the selection: "foo" selected in "**foo**".
        var outside = Math.Min(RunBefore(text, start, marker[0]), RunAfter(text, start + length, marker[0]));
        if (IsPresent(marker, outside))
            return new TextEdit(start - len, length + 2 * len, selected, start - len, length);

        var (open, close) = Markers(marker, selected);
        return new TextEdit(start, length, open + selected + close, start + open.Length, length);
    }

    /// <summary>
    /// Emphasis cannot span a paragraph break, so a multi-line selection is
    /// formatted line by line. If every line is already formatted the format is
    /// removed from all of them; otherwise it is added where missing.
    /// </summary>
    private static TextEdit ToggleInlinePerLine(string text, int start, int length, string marker)
    {
        var lines = text.Substring(start, length).Split('\n');
        var parts = lines.Select(SplitEdgeWhitespace).ToList();

        var formatted = parts.Where(p => p.Core.Length > 0).ToList();
        var removing = formatted.Count > 0 && formatted.All(p => IsWrappedInside(p.Core, marker));

        var builder = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) builder.Append('\n');

            var (lead, core, trail) = parts[i];
            if (core.Length == 0)
            {
                builder.Append(lead).Append(trail);
                continue;
            }

            string updated;
            if (removing) updated = core[marker.Length..^marker.Length];
            else if (IsWrappedInside(core, marker)) updated = core;
            else
            {
                var (open, close) = Markers(marker, core);
                updated = open + core + close;
            }

            builder.Append(lead).Append(updated).Append(trail);
        }

        var replacement = builder.ToString();
        return new TextEdit(start, length, replacement, start, replacement.Length);
    }

    private static (string Lead, string Core, string Trail) SplitEdgeWhitespace(string line)
    {
        var s = 0;
        while (s < line.Length && char.IsWhiteSpace(line[s])) s++;
        var e = line.Length;
        while (e > s && char.IsWhiteSpace(line[e - 1])) e--;
        return (line[..s], line[s..e], line[e..]);
    }

    /// <summary>Inline code around text that itself holds a backtick needs a double-backtick fence.</summary>
    private static (string Open, string Close) Markers(string marker, string content) =>
        marker == "`" && content.Contains('`') ? ("`` ", " ``") : (marker, marker);

    private static bool IsWrappedInside(string s, string marker)
    {
        var c = marker[0];
        var lead = 0;
        while (lead < s.Length && s[lead] == c) lead++;
        if (lead == s.Length) return false;   // nothing but marker characters

        var trail = 0;
        while (trail < s.Length && s[s.Length - 1 - trail] == c) trail++;

        return IsPresent(marker, Math.Min(lead, trail));
    }

    /// <summary>
    /// Whether a run of marker characters of this length means the format is
    /// on. Bold and italic share <c>*</c>: a run of 3 is both, a run of 2 is
    /// bold only, so italic is "an odd run" and bold is "a run of at least 2".
    /// </summary>
    private static bool IsPresent(string marker, int run) => marker switch
    {
        "*" => run % 2 == 1,
        _ => run >= marker.Length
    };

    private static int RunBefore(string text, int index, char c)
    {
        var run = 0;
        while (index - run - 1 >= 0 && text[index - run - 1] == c) run++;
        return run;
    }

    private static int RunAfter(string text, int index, char c)
    {
        var run = 0;
        while (index + run < text.Length && text[index + run] == c) run++;
        return run;
    }

    private static (int Start, int End) WordAt(string text, int position)
    {
        static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

        var s = position;
        while (s > 0 && IsWordChar(text[s - 1])) s--;
        var e = position;
        while (e < text.Length && IsWordChar(text[e])) e++;
        return (s, e);
    }

    // ---------------------------------------------------------------------
    // Line formats: headings, lists, quote
    // ---------------------------------------------------------------------

    private static readonly Regex QuotePattern = new(@"^\s{0,3}>\s?", RegexOptions.Compiled);
    private static readonly Regex HeadingPattern = new(@"^\s{0,3}(#{1,6})(?:\s+|$)", RegexOptions.Compiled);
    private static readonly Regex TaskPattern = new(@"^(\s*)[-*+]\s+\[[ xX]\](?:\s+|$)", RegexOptions.Compiled);
    private static readonly Regex BulletPattern = new(@"^(\s*)[-*+]\s+", RegexOptions.Compiled);
    private static readonly Regex NumberedPattern = new(@"^(\s*)\d{1,9}[.)]\s+", RegexOptions.Compiled);
    private static readonly Regex IndentPattern = new(@"^\s*", RegexOptions.Compiled);

    private readonly record struct LineInfo(bool Quoted, string Indent, BlockKind Kind, string Body);

    private static LineInfo ParseLine(string line)
    {
        var quoted = false;
        var quote = QuotePattern.Match(line);
        if (quote.Success)
        {
            quoted = true;
            line = line[quote.Length..];
        }

        var heading = HeadingPattern.Match(line);
        if (heading.Success)
            return new LineInfo(quoted, string.Empty, BlockKind.Heading1 + heading.Groups[1].Length - 1, line[heading.Length..]);

        var task = TaskPattern.Match(line);
        if (task.Success)
            return new LineInfo(quoted, task.Groups[1].Value, BlockKind.Task, line[task.Length..]);

        var bullet = BulletPattern.Match(line);
        if (bullet.Success)
            return new LineInfo(quoted, bullet.Groups[1].Value, BlockKind.Bullet, line[bullet.Length..]);

        var numbered = NumberedPattern.Match(line);
        if (numbered.Success)
            return new LineInfo(quoted, numbered.Groups[1].Value, BlockKind.Numbered, line[numbered.Length..]);

        var indent = IndentPattern.Match(line).Value;
        return new LineInfo(quoted, indent, BlockKind.Paragraph, line[indent.Length..]);
    }

    /// <summary>The block kind of the line holding <paramref name="position"/> - for the toolbar's type picker.</summary>
    public static BlockKind BlockKindAt(string text, int position)
    {
        var (lineStart, lineEnd) = LineBounds(text, Math.Clamp(position, 0, text.Length));
        return ParseLine(text[lineStart..lineEnd]).Kind;
    }

    /// <summary>
    /// Sets every line the selection touches to <paramref name="kind"/>. With
    /// <paramref name="toggle"/>, lines that are all that kind already go back
    /// to plain paragraphs instead (that is how the list buttons behave; the
    /// type picker sets without toggling). Blank lines are left alone.
    /// </summary>
    public static TextEdit SetBlockKind(string text, int start, int length, BlockKind kind, bool toggle)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);
        var parsed = block.Lines.Select(ParseLine).ToList();

        var nonBlank = parsed.Where(p => p.Body.Trim().Length > 0 || p.Kind != BlockKind.Paragraph).ToList();
        if (toggle && nonBlank.Count > 0 && nonBlank.All(p => p.Kind == kind))
            kind = BlockKind.Paragraph;

        // Caret on an empty line: start the list/heading there, ready to type.
        if (parsed.Count == 1 && parsed[0].Kind == BlockKind.Paragraph && parsed[0].Body.Trim().Length == 0)
        {
            var starter = (parsed[0].Quoted ? "> " : string.Empty) + Prefix(kind, 1);
            return new TextEdit(block.Start, block.End - block.Start, starter, block.Start + starter.Length, 0);
        }

        // Numbering restarts for each nesting level: "1. 2." under "1." not "2. 3.".
        var numbers = new Dictionary<int, int>();
        var lines = new List<string>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++)
        {
            var p = parsed[i];
            if (p.Kind == BlockKind.Paragraph && p.Body.Trim().Length == 0)
            {
                lines.Add(block.Lines[i]);   // blank line: untouched
                continue;
            }

            var depth = p.Indent.Length;
            foreach (var deeper in numbers.Keys.Where(k => k > depth).ToList()) numbers.Remove(deeper);
            var number = numbers[depth] = numbers.GetValueOrDefault(depth) + 1;

            var prefix = Prefix(kind, number);

            // Headings cannot be indented (four spaces would make them code);
            // lists keep their indent so nesting survives a change of list type.
            var indent = kind is >= BlockKind.Heading1 and <= BlockKind.Heading6 ? string.Empty : p.Indent;
            lines.Add((p.Quoted ? "> " : string.Empty) + indent + prefix + p.Body);
        }

        return block.Replace(text, lines, start, length);
    }

    private static string Prefix(BlockKind kind, int number) => kind switch
    {
        BlockKind.Paragraph => string.Empty,
        BlockKind.Bullet => "- ",
        BlockKind.Numbered => $"{number}. ",
        BlockKind.Task => "- [ ] ",
        _ => new string('#', kind - BlockKind.Heading1 + 1) + " "
    };

    /// <summary>
    /// Quotes every line the selection touches, or unquotes them when they are
    /// all quoted already. Blank lines inside the block are quoted too, so a
    /// multi-paragraph quote stays one quote.
    /// </summary>
    public static TextEdit ToggleQuote(string text, int start, int length)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);

        var nonBlank = block.Lines.Where(l => l.Trim().Length > 0).ToList();
        var removing = nonBlank.Count > 0 && nonBlank.All(l => QuotePattern.IsMatch(l));

        var lines = block.Lines.Select(line =>
        {
            if (removing)
            {
                var m = QuotePattern.Match(line);
                return m.Success ? line[m.Length..] : line;
            }

            if (line.Trim().Length == 0) return block.Lines.Count == 1 ? "> " : ">";
            return "> " + line;
        }).ToList();

        return block.Replace(text, lines, start, length);
    }

    // ---------------------------------------------------------------------
    // Blocks: fenced code, link, table, horizontal rule
    // ---------------------------------------------------------------------

    /// <summary>
    /// Fences the lines the selection touches as a code block in
    /// <paramref name="language"/>. A selection that is already exactly a
    /// fenced block (fence lines included) is unfenced instead.
    /// </summary>
    public static TextEdit ToggleCodeBlock(string text, int start, int length, string language)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);
        var lines = block.Lines;

        if (lines.Count >= 2
            && lines[0].TrimStart().StartsWith("```", StringComparison.Ordinal)
            && lines[^1].Trim() == "```")
        {
            return block.Replace(text, lines.Skip(1).Take(lines.Count - 2).ToList(), start, length, selectAll: true);
        }

        var nl = DetectNewline(text);
        var open = "```" + language.Trim();

        if (lines.Count == 1 && lines[0].Trim().Length == 0)
        {
            // Empty line: insert an empty block and put the caret inside it.
            var empty = open + nl + nl + "```";
            return new TextEdit(block.Start, block.End - block.Start, empty, block.Start + open.Length + nl.Length, 0);
        }

        var content = string.Join(nl, lines);
        var fenced = open + nl + content + nl + "```";
        return new TextEdit(block.Start, block.End - block.Start, fenced, block.Start + open.Length + nl.Length, content.Length);
    }

    /// <summary>
    /// Makes a link. Selected text becomes the link text with the URL part
    /// selected for typing; a selected URL becomes the target with the text
    /// part selected; nothing selected inserts a template.
    /// </summary>
    public static TextEdit InsertLink(string text, int start, int length)
    {
        (start, length) = Clamp(text, start, length);
        var selected = text.Substring(start, length);
        var trimmed = selected.Trim();

        if (trimmed.Length > 0 && !trimmed.Contains('\n') && LooksLikeUrl(trimmed))
        {
            const string label = "link text";
            return new TextEdit(start, length, $"[{label}]({trimmed})", start + 1, label.Length);
        }

        if (trimmed.Length > 0 && !trimmed.Contains('\n'))
        {
            const string url = "https://";
            var replacement = $"[{trimmed}]({url})";
            return new TextEdit(start, length, replacement, start + trimmed.Length + 3, url.Length);
        }

        const string template = "[link text](https://)";
        return new TextEdit(start, length, template, start + 1, "link text".Length);
    }

    private static bool LooksLikeUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Inserts a two-column table below the caret's line, with the first header cell selected.</summary>
    public static TextEdit InsertTable(string text, int position)
    {
        var nl = DetectNewline(text);
        var table = string.Join(nl,
            "| Column 1 | Column 2 |",
            "| -------- | -------- |",
            "|          |          |");

        return InsertBlock(text, position, table, selectOffset: 2, selectLength: "Column 1".Length);
    }

    /// <summary>
    /// Inserts a horizontal rule on its own line. The blank line before it
    /// matters: "text" directly above "---" would turn the text into a heading.
    /// </summary>
    public static TextEdit InsertHorizontalRule(string text, int position) =>
        InsertBlock(text, position, "---", selectOffset: 3, selectLength: 0);

    /// <summary>
    /// Inserts a block on its own, separated from surrounding text by blank
    /// lines. A blank current line is used in place; otherwise the block goes
    /// after the current line.
    /// </summary>
    private static TextEdit InsertBlock(string text, int position, string blockText, int selectOffset, int selectLength)
    {
        position = Math.Clamp(position, 0, text.Length);
        var nl = DetectNewline(text);
        var (lineStart, lineEnd) = LineBounds(text, position);
        var lineIsBlank = text[lineStart..lineEnd].Trim().Length == 0;

        int at, replace;
        string before;
        if (lineIsBlank)
        {
            at = lineStart;
            replace = lineEnd - lineStart;
            before = lineStart > 0 && !PreviousLineIsBlank(text, lineStart) ? nl : string.Empty;
        }
        else
        {
            at = lineEnd;
            replace = 0;
            before = nl + nl;
        }

        // A blank line after, too, unless the block ends the text or is
        // already followed by one.
        var after = NextLineIsBlankOrEnd(text, at + replace) ? string.Empty : nl;

        var replacement = before + blockText + after;
        return new TextEdit(at, replace, replacement, at + before.Length + selectOffset, selectLength);
    }

    private static bool PreviousLineIsBlank(string text, int lineStart)
    {
        // lineStart is just past a '\n'.
        var prevEnd = lineStart - 1;
        if (prevEnd > 0 && text[prevEnd - 1] == '\r') prevEnd--;
        var prevStart = prevEnd == 0 ? 0 : text.LastIndexOf('\n', prevEnd - 1) + 1;
        return text[prevStart..prevEnd].Trim().Length == 0;
    }

    private static bool NextLineIsBlankOrEnd(string text, int lineEnd)
    {
        // lineEnd is at "\r\n", "\n" or the end of the text.
        if (lineEnd >= text.Length) return true;
        var next = text.IndexOf('\n', lineEnd);
        if (next < 0) return true;
        var (s, e) = LineBounds(text, next + 1);
        return text[s..e].Trim().Length == 0;
    }

    // ---------------------------------------------------------------------
    // Shared helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// The editor's newline. The WPF TextBox inserts CRLF on Enter, so CRLF is
    /// assumed when the text does not say otherwise.
    /// </summary>
    private static string DetectNewline(string text)
    {
        var lf = text.IndexOf('\n');
        if (lf < 0) return "\r\n";
        return lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
    }

    private static (int Start, int Length) Clamp(string text, int start, int length)
    {
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        return (start, length);
    }

    /// <summary>Start and end (excluding the line break) of the line holding <paramref name="position"/>.</summary>
    private static (int Start, int End) LineBounds(string text, int position)
    {
        var s = position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
        var e = text.IndexOf('\n', position);
        if (e < 0) e = text.Length;
        if (e > s && text[e - 1] == '\r') e--;
        return (s, e);
    }

    /// <summary>The whole lines a selection touches, with their line endings kept so they can be put back.</summary>
    private sealed class LineBlock
    {
        public int Start { get; private init; }
        public int End { get; private init; }
        public List<string> Lines { get; private init; } = new();
        private List<string> Endings { get; init; } = new();

        public static LineBlock Of(string text, int start, int length)
        {
            var end = start + length;

            // A selection that ends at the very start of a line (a whole-line
            // selection made by dragging down) does not include that line.
            if (length > 0 && text[end - 1] == '\n') end--;

            var blockStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
            var blockEnd = text.IndexOf('\n', Math.Max(end, blockStart));
            if (blockEnd < 0) blockEnd = text.Length;
            if (blockEnd > blockStart && text[blockEnd - 1] == '\r') blockEnd--;

            var lines = new List<string>();
            var endings = new List<string>();
            foreach (var raw in text[blockStart..blockEnd].Split('\n'))
            {
                var cr = raw.EndsWith('\r');
                lines.Add(cr ? raw[..^1] : raw);
                endings.Add(cr ? "\r\n" : "\n");
            }

            return new LineBlock { Start = blockStart, End = blockEnd, Lines = lines, Endings = endings };
        }

        /// <summary>
        /// Replaces the block with <paramref name="newLines"/>. A caret on a single
        /// line keeps its place relative to the end of that line (so it stays on
        /// the same word as a prefix is added or removed); otherwise the whole new
        /// block is selected so the next click applies to the same lines.
        /// </summary>
        public TextEdit Replace(string text, IReadOnlyList<string> newLines, int selStart, int selLength, bool selectAll = false)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < newLines.Count; i++)
            {
                if (i > 0) builder.Append(i - 1 < Endings.Count ? Endings[i - 1] : Endings[^1]);
                builder.Append(newLines[i]);
            }

            var replacement = builder.ToString();
            var oldLength = End - Start;

            if (!selectAll && Lines.Count == 1 && newLines.Count == 1)
            {
                var fromEnd = End - (selStart + selLength);
                var caret = Math.Max(Start, Start + replacement.Length - Math.Max(0, fromEnd));
                return new TextEdit(Start, oldLength, replacement, Math.Max(Start, caret - selLength), Math.Min(selLength, replacement.Length));
            }

            return new TextEdit(Start, oldLength, replacement, Start, replacement.Length);
        }
    }
}
