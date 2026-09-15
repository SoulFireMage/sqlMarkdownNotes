namespace DevNotes.Data;

/// <summary>Outcome of a write that is guarded by a <c>ROWVERSION</c> compare.</summary>
public enum SaveResult
{
    /// <summary>The row was written.</summary>
    Saved,

    /// <summary>The row exists but its <c>RowVer</c> no longer matches what was loaded.</summary>
    Conflict,

    /// <summary>No matching live row - it was soft-deleted (or never existed).</summary>
    NotFound
}