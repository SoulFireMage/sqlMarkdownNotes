namespace DevNotes.Data;

/// <summary>Row shape for the note list pane - deliberately excludes the body.</summary>
public sealed class NoteSummary
{
    public int NoteId { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>UTC.</summary>
    public DateTime EditedDate { get; set; }

    /// <summary><c>Environment.MachineName</c> of the last machine to save this note.</summary>
    public string EditedOn { get; set; } = string.Empty;

    /// <summary>The folder the note is filed in; null when unfiled.</summary>
    public int? FolderId { get; set; }

    /// <summary>Second line of the list item: local time plus the machine it came from.</summary>
    public string EditedLine => $"{Timestamps.Format(EditedDate)} · {EditedOn}";

    /// <summary>The title as shown in the list - notes are allowed to have no title.</summary>
    public string TitleDisplay => string.IsNullOrWhiteSpace(Title) ? "(untitled)" : Title;
}