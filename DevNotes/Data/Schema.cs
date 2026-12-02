using Dapper;
using Microsoft.Data.SqlClient;

namespace DevNotes.Data;

/// <summary>
/// Idempotent DDL bootstrap plus the schema-version check. Runs on every startup.
///
/// The DDL below is kept as literal batches rather than one script because
/// <c>GO</c> is not T-SQL - it is a batch separator understood by SSMS and
/// sqlcmd, not by <see cref="SqlCommand"/>. Pasting the lot into a single
/// ExecuteNonQuery gets a syntax error. So the script is split on <c>GO</c>
/// here and each batch is executed separately.
/// </summary>
public static class Schema
{
    /// <summary>The schema version this build of the app expects.</summary>
    public const int CurrentVersion = 3;

    /// <summary>
    /// Creation blocks. Every statement is guarded by an IF NOT EXISTS, so
    /// re-running them is a no-op.
    /// </summary>
    private const string CreateDdl = """
        -- CREATE SCHEMA must be the first statement in its batch,
        -- hence EXEC rather than a bare statement inside the IF.
        IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'Kat')
            EXEC('CREATE SCHEMA Kat');
        GO

        IF NOT EXISTS (SELECT 1 FROM sys.tables t
                       JOIN sys.schemas s ON s.schema_id = t.schema_id
                       WHERE s.name = 'Kat' AND t.name = 'SchemaVersion')
        BEGIN
            CREATE TABLE Kat.SchemaVersion (Version INT NOT NULL);
            INSERT INTO Kat.SchemaVersion (Version) VALUES (0);
        END
        GO

        IF NOT EXISTS (SELECT 1 FROM sys.tables t
                       JOIN sys.schemas s ON s.schema_id = t.schema_id
                       WHERE s.name = 'Kat' AND t.name = 'DevNotes')
        BEGIN
            CREATE TABLE Kat.DevNotes (
                NoteId       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DevNotes PRIMARY KEY,
                Title        NVARCHAR(200)     NOT NULL,
                Content      NVARCHAR(MAX)     NOT NULL,
                CreatedDate  DATETIME2(0)      NOT NULL CONSTRAINT DF_DevNotes_Created DEFAULT SYSUTCDATETIME(),
                CreatedOn    NVARCHAR(100)     NOT NULL,
                EditedDate   DATETIME2(0)      NOT NULL CONSTRAINT DF_DevNotes_Edited  DEFAULT SYSUTCDATETIME(),
                EditedOn     NVARCHAR(100)     NOT NULL,
                IsDeleted    BIT               NOT NULL CONSTRAINT DF_DevNotes_Deleted DEFAULT 0,
                RowVer       ROWVERSION        NOT NULL
            );
            CREATE INDEX IX_DevNotes_EditedDate
                ON Kat.DevNotes (EditedDate DESC) WHERE IsDeleted = 0;
        END
        GO

        IF NOT EXISTS (SELECT 1 FROM sys.tables t
                       JOIN sys.schemas s ON s.schema_id = t.schema_id
                       WHERE s.name = 'Kat' AND t.name = 'Tags')
        BEGIN
            CREATE TABLE Kat.Tags (
                TagId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Tags PRIMARY KEY,
                Name  NVARCHAR(50)      NOT NULL CONSTRAINT UQ_Tags_Name UNIQUE
            );
            CREATE TABLE Kat.DevNoteTags (
                NoteId INT NOT NULL CONSTRAINT FK_DevNoteTags_Note REFERENCES Kat.DevNotes(NoteId),
                TagId  INT NOT NULL CONSTRAINT FK_DevNoteTags_Tag  REFERENCES Kat.Tags(TagId),
                CONSTRAINT PK_DevNoteTags PRIMARY KEY (NoteId, TagId)
            );
            CREATE INDEX IX_DevNoteTags_TagId ON Kat.DevNoteTags (TagId);
        END
        """;

    /// <summary>
    /// Numbered migration blocks. Adding a column later means appending a block
    /// here and bumping <see cref="CurrentVersion"/> - not a manual production
    /// job.
    /// Each block must be safe to run more than once.
    /// </summary>
    private static readonly (int Version, string Script)[] Migrations =
    {
        (1, "UPDATE Kat.SchemaVersion SET Version = 1 WHERE Version < 1;"),

        // Folders. The note-to-folder link is its own table rather than a
        // column on Kat.DevNotes, for two reasons: it needs no ALTER of the main
        // table, and moving a note between folders does not touch the note's
        // row - so it does not change RowVer, and filing a note on one machine
        // never makes the other machine's next save of it report a conflict.
        // Only the CREATEs need DDL rights, and they run only when the tables
        // are missing, so a login without DDL rights is fine once a DBA has run
        // this block by hand (it is in the README).
        (2, """
            IF NOT EXISTS (SELECT 1 FROM sys.tables t
                           JOIN sys.schemas s ON s.schema_id = t.schema_id
                           WHERE s.name = 'Kat' AND t.name = 'Folders')
            BEGIN
                CREATE TABLE Kat.Folders (
                    FolderId       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Folders PRIMARY KEY,
                    ParentFolderId INT               NULL     CONSTRAINT FK_Folders_Parent REFERENCES Kat.Folders(FolderId),
                    Name           NVARCHAR(100)     NOT NULL,
                    CreatedDate    DATETIME2(0)      NOT NULL CONSTRAINT DF_Folders_Created DEFAULT SYSUTCDATETIME(),
                    CreatedOn      NVARCHAR(100)     NOT NULL
                );
                CREATE INDEX IX_Folders_ParentFolderId ON Kat.Folders (ParentFolderId);
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.tables t
                           JOIN sys.schemas s ON s.schema_id = t.schema_id
                           WHERE s.name = 'Kat' AND t.name = 'DevNoteFolders')
            BEGIN
                CREATE TABLE Kat.DevNoteFolders (
                    NoteId   INT NOT NULL CONSTRAINT PK_DevNoteFolders PRIMARY KEY
                                          CONSTRAINT FK_DevNoteFolders_Note REFERENCES Kat.DevNotes(NoteId),
                    FolderId INT NOT NULL CONSTRAINT FK_DevNoteFolders_Folder REFERENCES Kat.Folders(FolderId)
                );
                CREATE INDEX IX_DevNoteFolders_FolderId ON Kat.DevNoteFolders (FolderId);
            END;

            UPDATE Kat.SchemaVersion SET Version = 2 WHERE Version < 2;
            """),

        // Templates: named markdown, kept per database. Standalone - nothing
        // references it - so it can be dropped without touching notes.
        (3, """
            IF NOT EXISTS (SELECT 1 FROM sys.tables t
                           JOIN sys.schemas s ON s.schema_id = t.schema_id
                           WHERE s.name = 'Kat' AND t.name = 'NoteTemplates')
            BEGIN
                CREATE TABLE Kat.NoteTemplates (
                    TemplateId  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_NoteTemplates PRIMARY KEY,
                    Name        NVARCHAR(100)     NOT NULL CONSTRAINT UQ_NoteTemplates_Name UNIQUE,
                    Content     NVARCHAR(MAX)     NOT NULL,
                    CreatedDate DATETIME2(0)      NOT NULL CONSTRAINT DF_NoteTemplates_Created DEFAULT SYSUTCDATETIME(),
                    CreatedOn   NVARCHAR(100)     NOT NULL,
                    EditedDate  DATETIME2(0)      NOT NULL CONSTRAINT DF_NoteTemplates_Edited  DEFAULT SYSUTCDATETIME(),
                    EditedOn    NVARCHAR(100)     NOT NULL
                );
            END;

            UPDATE Kat.SchemaVersion SET Version = 3 WHERE Version < 3;
            """)
    };

    /// <summary>
    /// Creates the <c>Kat</c> schema and tables if they are missing, applies
    /// the migration blocks, and reports whether this app understands the
    /// database it just connected to.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The database is a version this build does not know about.
    /// </exception>
    public static void EnsureCreated(string connectionString)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();

        // The client login may well have no DDL rights at all, so do not assume
        // the app can create anything: detect first, and only issue the create
        // batches when the objects are genuinely absent. If they are absent and
        // the login cannot create them, the exception surfaces to the caller,
        // which reports it rather than pretending the bootstrap succeeded.
        var alreadyDeployed = cn.ExecuteScalar<int>(
            """
            SELECT COUNT(*)
              FROM sys.tables t
              JOIN sys.schemas s ON s.schema_id = t.schema_id
             WHERE s.name = 'Kat' AND t.name = 'DevNotes';
            """) > 0;

        if (!alreadyDeployed)
        {
            foreach (var batch in SplitBatches(CreateDdl))
                cn.Execute(batch);
        }

        foreach (var (version, script) in Migrations)
        {
            if (version <= CurrentVersion)
                cn.Execute(script);
        }

        var versionInDb = cn.ExecuteScalar<int?>("SELECT MAX(Version) FROM Kat.SchemaVersion") ?? 0;
        if (versionInDb > CurrentVersion)
        {
            throw new InvalidOperationException(
                $"The database is at schema version {versionInDb} but this build of DevNotes " +
                $"only understands version {CurrentVersion}. Update the app.");
        }
    }

    /// <summary>
    /// Splits a script on <c>GO</c> batch separators. <c>GO</c> must be alone on
    /// its line (surrounding whitespace aside), which is how it is written above.
    /// It does not attempt to understand <c>GO</c> inside string literals -
    /// there are none in this DDL.
    /// </summary>
    internal static IReadOnlyList<string> SplitBatches(string script)
    {
        var batches = new List<string>();
        var current = new List<string>();

        foreach (var line in script.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                var batch = string.Join('\n', current).Trim();
                if (batch.Length > 0) batches.Add(batch);
                current.Clear();
            }
            else
            {
                current.Add(line.TrimEnd('\r'));
            }
        }

        var last = string.Join('\n', current).Trim();
        if (last.Length > 0) batches.Add(last);

        return batches;
    }
}