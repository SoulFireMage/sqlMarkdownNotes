namespace DevNotes.Data;

/// <summary>
/// A folder in the note tree. Folders nest through <see cref="ParentFolderId"/>
/// (null = top level). A note lives in at most one folder; notes in none are
/// "Unfiled".
/// </summary>
public sealed class Folder
{
    public int FolderId { get; set; }

    public int? ParentFolderId { get; set; }

    public string Name { get; set; } = string.Empty;
}
