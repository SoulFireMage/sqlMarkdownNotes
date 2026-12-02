using System.Text.RegularExpressions;

namespace DevNotes.Editing;

/// <summary>
/// To-do list helpers: tick/untick, list continuation on Enter, nesting with
/// Tab / Shift+Tab, and moving lines up and down. Like the rest of the
/// formatter these are pure functions over the text and selection; a null
/// result means "not mine - let the editor handle the key normally".
/// </summary>
public static partial class MarkdownFormatter
{
    /// <summary>A task item's checkbox: prefix up to "[", the mark, and "]". Quoted and numbered tasks count.</summary>
    private static readonly Regex TaskBoxPattern = new(
        @"^((?:\s{0,3}>\s?)*\s*(?:[-*+]|\d{1,9}[.)])\s+\[)([ xX])(\])", RegexOptions.Compiled);

    /// <summary>Any list item, split into the parts list continuation needs.</summary>
    private static readonly Regex ListItemPattern = new(
        @"^(?<quote>(?:\s{0,3}>\s?)*)(?<indent>[ \t]*)(?<marker>[-*+]|(?<num>\d{1,9})(?<delim>[.)]))(?<space>[ \t]+)(?<task>\[[ xX]\](?:[ \t]+|$))?",
        RegexOptions.Compiled);

    private static readonly Regex QuotePrefixPattern = new(@"^(?:\s{0,3}>\s?)*", RegexOptions.Compiled);

    /// <summary>
    /// Ticks the task items the selection touches - or unticks them all if
    /// they are all ticked already. Lines that are not tasks yet are turned
    /// into (unticked) tasks instead, so the one button covers "make this a
    /// to-do list" and "mark these done".
    /// </summary>
    public static TextEdit ToggleTaskDone(string text, int start, int length)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);
        var matches = block.Lines.Select(l => TaskBoxPattern.Match(l)).ToList();

        if (!matches.Any(m => m.Success))
            return SetBlockKind(text, start, length, BlockKind.Task, toggle: false);

        var tick = matches.Any(m => m.Success && m.Groups[2].Value == " ");
        var lines = block.Lines
            .Select((line, i) => matches[i].Success
                ? matches[i].Groups[1].Value + (tick ? "x" : " ") + line[matches[i].Groups[3].Index..]
                : line)
            .ToList();

        // Same length in and out, so the selection is simply kept.
        var edit = block.Replace(text, lines, start, length);
        return edit with { SelectionStart = start, SelectionLength = length };
    }

    /// <summary>
    /// Flips the checkbox on source line <paramref name="lineIndex"/> (0-based) -
    /// what a click on a checkbox in the preview does. Null if that line holds
    /// no checkbox (the text changed since the preview was rendered). The
    /// caller's selection is kept as it was: one character is swapped for one.
    /// </summary>
    public static TextEdit? ToggleTaskOnLine(string text, int lineIndex, int selectionStart, int selectionLength)
    {
        var lineStart = 0;
        for (var i = 0; i < lineIndex; i++)
        {
            var lf = text.IndexOf('\n', lineStart);
            if (lf < 0) return null;
            lineStart = lf + 1;
        }

        var (s, e) = LineBounds(text, lineStart);
        var m = TaskBoxPattern.Match(text[s..e]);
        if (!m.Success) return null;

        var at = s + m.Groups[2].Index;
        var mark = m.Groups[2].Value == " " ? "x" : " ";
        return new TextEdit(at, 1, mark, selectionStart, selectionLength);
    }

    /// <summary>
    /// Enter at the end of (or inside) a list item starts the next item -
    /// "- [ ] " after a task, the next number after a numbered item. Enter on
    /// an item with nothing in it ends the list instead. Null when the caret is
    /// not on a list item (or is inside a fenced code block): Enter as normal.
    /// </summary>
    public static TextEdit? ContinueList(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        if (IsInsideFence(text, caret)) return null;

        var (lineStart, lineEnd) = LineBounds(text, caret);
        var line = text[lineStart..lineEnd];
        var m = ListItemPattern.Match(line);
        if (!m.Success || caret - lineStart < m.Length) return null;

        var quote = m.Groups["quote"].Value;

        if (line[m.Length..].Trim().Length == 0)
        {
            // An empty item: Enter ends the list, leaving a plain (or quoted) blank line.
            var ending = quote.TrimEnd();
            return new TextEdit(lineStart, lineEnd - lineStart, ending, lineStart + ending.Length, 0);
        }

        var marker = m.Groups["num"].Success
            ? $"{long.Parse(m.Groups["num"].Value) + 1}{m.Groups["delim"].Value}"
            : m.Groups["marker"].Value;
        var task = m.Groups["task"].Success ? "[ ] " : string.Empty;

        var insert = DetectNewline(text) + quote + m.Groups["indent"].Value + marker + " " + task;

        // Spaces before the caret would be left dangling at the end of the old item.
        var trimFrom = caret;
        while (trimFrom > lineStart + m.Length && text[trimFrom - 1] == ' ') trimFrom--;

        return new TextEdit(trimFrom, caret - trimFrom, insert, trimFrom + insert.Length, 0);
    }

    /// <summary>
    /// Tab / Shift+Tab: nests (or un-nests) the list items the selection
    /// touches, making sub-tasks. A caret on a line that is not a list item
    /// returns null for Tab, so a plain Tab still types a tab.
    /// </summary>
    public static TextEdit? Indent(string text, int start, int length, bool outdent)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);

        if (!outdent && length == 0 && !ListItemPattern.IsMatch(block.Lines[0])) return null;

        var unit = IndentUnit(text, block.Start);
        var lines = block.Lines.Select(line =>
        {
            if (line.Trim().Length == 0) return line;

            var quote = QuotePrefixPattern.Match(line).Value;
            var rest = line[quote.Length..];

            if (!outdent) return quote + new string(' ', unit) + rest;

            if (rest.StartsWith('\t')) return quote + rest[1..];
            var spaces = 0;
            while (spaces < unit && spaces < rest.Length && rest[spaces] == ' ') spaces++;
            return quote + rest[spaces..];
        }).ToList();

        return block.Replace(text, lines, start, length);
    }

    /// <summary>
    /// How far a nested item must be indented to belong to the item above: the
    /// width of that item's marker ("- " is 2, "10. " is 4). 2 when unsure.
    /// </summary>
    private static int IndentUnit(string text, int blockStart)
    {
        if (blockStart == 0) return 2;

        var (s, e) = LineBounds(text, blockStart - 1);
        var m = ListItemPattern.Match(text[s..e]);
        return m.Success && m.Groups["num"].Success
            ? m.Groups["marker"].Length + m.Groups["space"].Length
            : 2;
    }

    /// <summary>
    /// Alt+Up / Alt+Down: moves the lines the selection touches past the line
    /// above or below - reordering to-do items without cut and paste. The
    /// selection travels with them. Null at the top or bottom of the text.
    /// </summary>
    public static TextEdit? MoveLines(string text, int start, int length, bool up)
    {
        (start, length) = Clamp(text, start, length);
        var block = LineBlock.Of(text, start, length);
        var blockText = text[block.Start..block.End];

        if (up)
        {
            if (block.Start == 0) return null;

            var (ps, pe) = LineBounds(text, block.Start - 1);
            var between = text[pe..block.Start];
            var previous = text[ps..pe];
            var shift = previous.Length + between.Length;

            return new TextEdit(ps, block.End - ps, blockText + between + previous, start - shift, length);
        }
        else
        {
            var lf = text.IndexOf('\n', block.End);
            if (lf < 0) return null;

            var (ns, ne) = LineBounds(text, lf + 1);
            var between = text[block.End..ns];
            var next = text[ns..ne];
            var shift = next.Length + between.Length;

            return new TextEdit(block.Start, ne - block.Start, next + between + blockText, start + shift, length);
        }
    }

    /// <summary>Replaces the selection with <paramref name="value"/> and puts the caret after it.</summary>
    public static TextEdit InsertText(string text, int start, int length, string value)
    {
        (start, length) = Clamp(text, start, length);
        return new TextEdit(start, length, value, start + value.Length, 0);
    }

    /// <summary>Whether <paramref name="position"/> is inside a ``` or ~~~ fenced code block.</summary>
    private static bool IsInsideFence(string text, int position)
    {
        var inside = false;
        var lineStart = 0;
        var (caretLineStart, _) = LineBounds(text, position);

        while (lineStart < caretLineStart)
        {
            var (s, e) = LineBounds(text, lineStart);
            var trimmed = text[s..e].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                inside = !inside;

            var lf = text.IndexOf('\n', lineStart);
            if (lf < 0) break;
            lineStart = lf + 1;
        }

        return inside;
    }
}
