namespace DevNotes.Data;

/// <summary>
/// A reusable piece of markdown kept in <c>Kat.NoteTemplates</c>. Names are
/// unique. Placeholders such as <c>{{date}}</c> are stored as written and only
/// filled in when the template is used (see <c>Templates.TemplateText</c>).
/// </summary>
public sealed class NoteTemplate
{
    public int TemplateId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    /// <summary>UTC.</summary>
    public DateTime EditedDate { get; set; }

    public string EditedOn { get; set; } = string.Empty;

    public string EditedLine => $"{Timestamps.Format(EditedDate)} · {EditedOn}";
}

/// <summary>Outcome of <see cref="NoteRepository.SaveTemplate"/>.</summary>
public enum TemplateSaveResult
{
    Created,
    Replaced,

    /// <summary>A template of that name exists and replacing was not allowed; nothing was written.</summary>
    NameTaken
}
