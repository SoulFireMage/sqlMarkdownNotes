using System.Text;

namespace DevNotes.Transfer;

/// <summary>
/// "Copy for Claude": the note's markdown, unchanged, inside a light XML-style
/// wrapper that carries its title, folder, last edit and to-do progress.
///
/// Markdown is already the format Claude reads best, so the content is not
/// converted. What helps is context and clear boundaries: when several notes
/// are pasted at once, Anthropic's own prompting guidance is to put each
/// document in its own tags with its metadata alongside, so the model can tell
/// them apart and refer to them by name. That is all this does - it costs a
/// few tokens per note.
/// </summary>
public static class ClaudeFormat
{
    public sealed record NoteInfo(
        string Title, string? Folder, DateTime? EditedUtc, string? EditedOn, int TasksDone, int TasksTotal, string Content);

    public static string Note(NoteInfo note)
    {
        var builder = new StringBuilder("<note");
        Attr(builder, "title", note.Title);
        if (!string.IsNullOrWhiteSpace(note.Folder)) Attr(builder, "folder", note.Folder!);
        if (note.EditedUtc is { } edited)
        {
            var local = DateTime.SpecifyKind(edited, DateTimeKind.Utc).ToLocalTime();
            Attr(builder, "updated", local.ToString("yyyy-MM-dd HH:mm"));
        }
        if (!string.IsNullOrWhiteSpace(note.EditedOn)) Attr(builder, "by", note.EditedOn!);
        if (note.TasksTotal > 0) Attr(builder, "tasks", $"{note.TasksDone} of {note.TasksTotal} done");
        builder.Append(">\n");
        builder.Append(note.Content.Replace("\r\n", "\n").Trim('\n'));
        builder.Append("\n</note>");
        return builder.ToString();
    }

    /// <summary>Several notes, one wrapper each, inside a parent that says what the set is.</summary>
    public static string Notes(string scope, IReadOnlyList<NoteInfo> notes)
    {
        var builder = new StringBuilder("<notes");
        Attr(builder, "scope", scope);
        Attr(builder, "count", notes.Count.ToString());
        var done = notes.Sum(n => n.TasksDone);
        var total = notes.Sum(n => n.TasksTotal);
        if (total > 0) Attr(builder, "tasks", $"{done} of {total} done");
        builder.Append(">\n");

        foreach (var note in notes)
            builder.Append(Note(note)).Append("\n\n");

        builder.Append("</notes>");
        return builder.ToString();
    }

    private static void Attr(StringBuilder builder, string name, string value) =>
        builder.Append(' ').Append(name).Append("=\"")
               .Append(value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace("\r", " ").Replace("\n", " "))
               .Append('"');
}
