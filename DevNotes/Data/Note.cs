namespace DevNotes.Data;

/// <summary>
/// A full note, as held in memory while it is open in the editor.
/// <c>RowVer</c> is the SQL Server <c>ROWVERSION</c> of the row as loaded; it is
/// the staleness guard that the save path compares against (see §6 of the plan).
/// </summary>
public sealed class Note
{
    public int NoteId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    /// <summary>UTC.</summary>
    public DateTime CreatedDate { get; set; }

    /// <summary><c>Environment.MachineName</c> of origin - attribution is by machine, not user.</summary>
    public string CreatedOn { get; set; } = string.Empty;

    /// <summary>UTC.</summary>
    public DateTime EditedDate { get; set; }

    /// <summary><c>Environment.MachineName</c> of the last machine to save this note.</summary>
    public string EditedOn { get; set; } = string.Empty;

    /// <summary>The 8-byte <c>ROWVERSION</c>. Dapper maps varbinary(8) to byte[] directly.</summary>
    public byte[] RowVer { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// The folder the note is filed in; null when unfiled. Not covered by
    /// <see cref="RowVer"/> - filing lives in its own table - and never written
    /// by a save; it is read so "save as new" can file the copy alongside.
    /// </summary>
    public int? FolderId { get; set; }

    /// <summary>Tag names, already lower-cased. Populated by a second query in <see cref="NoteRepository.Get"/>.</summary>
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
}