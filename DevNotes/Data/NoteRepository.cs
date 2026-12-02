using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace DevNotes.Data;

/// <summary>
/// Every query the app issues. Each method opens and disposes its own
/// connection - connection pooling handles this at the expected volume, so
/// there is deliberately no connection manager.
/// </summary>
public sealed class NoteRepository
{
    private const int MaxTagLength = 50;   // Kat.Tags.Name is NVARCHAR(50)

    private readonly string _connectionString;

    public NoteRepository(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A connection string is required.", nameof(connectionString));

        _connectionString = connectionString;
    }

    /// <summary>
    /// Note list, newest edit first, optionally filtered by a search query and
    /// a tag.
    ///
    /// The query is split into terms (whitespace-separated, or a "quoted
    /// phrase") and a note matches only when <b>every</b> term appears in its
    /// title or body, in any order - so <c>deploy iis</c> finds a note that
    /// mentions both, wherever they are.
    ///
    /// A leading-wildcard LIKE cannot use an index, so this is a table scan -
    /// deliberate and fine for a few hundred rows. Do not add full-text
    /// indexing.
    ///
    /// Search is a flat filter over notes and returns summaries only; it knows
    /// nothing about how the list pane groups them. A category/tag tree can be
    /// built from this result on the client, so the search does not need to
    /// change when the list does. The folder tree is exactly that: each summary
    /// carries its <c>FolderId</c> and the list pane filters on the client.
    /// </summary>
    public IReadOnlyList<NoteSummary> List(string? query, string? tag)
    {
        var terms = ParseSearchTerms(query);
        var parameters = new DynamicParameters();
        parameters.Add("tag", NormalizeTag(tag));

        var sql = new StringBuilder("""
            SELECT n.NoteId, n.Title, n.EditedDate, n.EditedOn, nf.FolderId
              FROM Kat.DevNotes n
              LEFT JOIN Kat.DevNoteFolders nf ON nf.NoteId = n.NoteId
             WHERE n.IsDeleted = 0
               AND (@tag IS NULL OR EXISTS (
                    SELECT 1 FROM Kat.DevNoteTags nt
                      JOIN Kat.Tags t ON t.TagId = nt.TagId
                     WHERE nt.NoteId = n.NoteId AND t.Name = @tag))
            """);

        // One parameterised predicate per term - user text is only ever a
        // parameter value, never part of the SQL.
        for (var i = 0; i < terms.Count; i++)
        {
            sql.Append($"""

                   AND (n.Title   COLLATE {SearchCollation} LIKE @q{i} ESCAPE '\'
                     OR n.Content COLLATE {SearchCollation} LIKE @q{i} ESCAPE '\')
                """);
            parameters.Add($"q{i}", "%" + EscapeLike(terms[i]) + "%");
        }

        sql.Append("\n ORDER BY n.EditedDate DESC;");

        using var cn = new SqlConnection(_connectionString);
        return cn.Query<NoteSummary>(sql.ToString(), parameters).ToList();
    }

    /// <summary>
    /// Search is case- and accent-insensitive whatever the database collation.
    /// The test container is case-insensitive, but the client database may not
    /// be, and search must not quietly behave differently there. An explicit
    /// collation on the column costs nothing extra: this is a scan regardless.
    /// </summary>
    private const string SearchCollation = "Latin1_General_100_CI_AI";

    /// <summary>More terms than this are ignored - each one adds a predicate.</summary>
    private const int MaxSearchTerms = 8;

    /// <summary>Longer terms are clamped, well inside LIKE's pattern limit.</summary>
    private const int MaxSearchTermLength = 100;

    private static readonly Regex SearchTermPattern = new("\"([^\"]*)\"|(\\S+)", RegexOptions.Compiled);

    /// <summary>
    /// Splits a search query into terms: words separated by whitespace, or a
    /// "quoted phrase" kept whole. A stray unmatched quote is dropped rather
    /// than searched for. Duplicate terms are removed. Empty input gives no
    /// terms, which lists every note.
    /// </summary>
    internal static IReadOnlyList<string> ParseSearchTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<string>();

        return SearchTermPattern.Matches(query)
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value.Trim('"'))
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Select(t => t.Length > MaxSearchTermLength ? t[..MaxSearchTermLength] : t)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxSearchTerms)
            .ToList();
    }

    /// <summary>
    /// Makes a term match literally. Without this, notes full of
    /// <c>snake_case</c> identifiers and <c>[bracketed]</c> SQL names would
    /// match the wrong things: in LIKE, <c>_</c> is any single character,
    /// <c>%</c> is any run, and <c>[...]</c> is a character set. The escape
    /// character itself is escaped first.
    /// </summary>
    internal static string EscapeLike(string term) => term
        .Replace(@"\", @"\\")
        .Replace("%", @"\%")
        .Replace("_", @"\_")
        .Replace("[", @"\[");

    /// <summary>A single note plus its tags, or null if it does not exist / is deleted.</summary>
    public Note? Get(int noteId)
    {
        const string sql = """
            SELECT n.NoteId, n.Title, n.Content, n.CreatedDate, n.CreatedOn, n.EditedDate, n.EditedOn, n.RowVer,
                   nf.FolderId
              FROM Kat.DevNotes n
              LEFT JOIN Kat.DevNoteFolders nf ON nf.NoteId = n.NoteId
             WHERE n.NoteId = @noteId AND n.IsDeleted = 0;
            """;

        using var cn = new SqlConnection(_connectionString);
        var note = cn.QuerySingleOrDefault<Note>(sql, new { noteId });
        if (note is null) return null;

        note.Tags = cn.Query<string>(
            """
            SELECT t.Name
              FROM Kat.DevNoteTags nt
              JOIN Kat.Tags t ON t.TagId = nt.TagId
             WHERE nt.NoteId = @noteId
             ORDER BY t.Name;
            """, new { noteId }).ToList();

        return note;
    }

    /// <summary>
    /// Inserts a new note, its tags and its folder in one transaction. Returns
    /// the new NoteId. If the folder has been deleted meanwhile (on the other
    /// machine) the note is saved unfiled rather than failing the save.
    /// </summary>
    public int Create(string title, string content, string machine, IEnumerable<string> tags, int? folderId = null)
    {
        const string sql = """
            INSERT INTO Kat.DevNotes (Title, Content, CreatedOn, EditedOn)
            OUTPUT INSERTED.NoteId
            VALUES (@title, @content, @machine, @machine);
            """;

        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var noteId = cn.ExecuteScalar<int>(sql, new { title, content, machine }, tx);
        ReplaceTags(cn, tx, noteId, tags);
        if (folderId is not null) FileNote(cn, tx, noteId, folderId.Value);

        tx.Commit();
        return noteId;
    }

    /// <summary>
    /// Saves an existing note against the <c>RowVer</c> that was loaded.
    /// Returns <see cref="SaveResult.Conflict"/> when the row moved underneath
    /// us - the caller decides what to do; this never auto-retries.
    /// </summary>
    public SaveResult Update(int noteId, string title, string content, string machine,
                             byte[] rowVer, IEnumerable<string> tags)
    {
        const string sql = """
            UPDATE Kat.DevNotes
               SET Title = @title,
                   Content = @content,
                   EditedDate = SYSUTCDATETIME(),
                   EditedOn = @machine
             WHERE NoteId = @noteId
               AND IsDeleted = 0
               AND RowVer = @rowVer;
            """;

        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var affected = cn.Execute(sql, new { noteId, title, content, machine, rowVer }, tx);

        if (affected == 1)
        {
            ReplaceTags(cn, tx, noteId, tags);
            tx.Commit();
            return SaveResult.Saved;
        }

        tx.Commit();   // nothing was written
        return LiveRowExists(cn, noteId) ? SaveResult.Conflict : SaveResult.NotFound;
    }

    /// <summary>Soft-delete, guarded by the same <c>RowVer</c> compare.</summary>
    public SaveResult SoftDelete(int noteId, byte[] rowVer)
    {
        const string sql = """
            UPDATE Kat.DevNotes
               SET IsDeleted = 1
             WHERE NoteId = @noteId
               AND IsDeleted = 0
               AND RowVer = @rowVer;
            """;

        using var cn = new SqlConnection(_connectionString);
        cn.Open();

        var affected = cn.Execute(sql, new { noteId, rowVer });
        if (affected == 1) return SaveResult.Saved;

        return LiveRowExists(cn, noteId) ? SaveResult.Conflict : SaveResult.NotFound;
    }

    /// <summary>
    /// Re-reads just the <c>RowVer</c> of a row. Called straight after a
    /// successful save - without refreshing the in-memory copy, the *next* save
    /// would falsely report a conflict.
    /// </summary>
    public byte[]? ReadRowVer(int noteId)
    {
        using var cn = new SqlConnection(_connectionString);
        return cn.ExecuteScalar<byte[]?>(
            "SELECT RowVer FROM Kat.DevNotes WHERE NoteId = @noteId;", new { noteId });
    }

    /// <summary>All known tag names, for the (Phase 2) tag filter.</summary>
    public IReadOnlyList<string> ListTags()
    {
        using var cn = new SqlConnection(_connectionString);
        return cn.Query<string>("SELECT Name FROM Kat.Tags ORDER BY Name;").ToList();
    }

    // ---------------------------------------------------------------------
    // Folders
    //
    // Two trusted authors, sequential use: folder edits are last-writer-wins,
    // with no RowVer. The guards that matter are structural - a folder can
    // never be moved inside itself, and deleting a folder never deletes notes.
    // ---------------------------------------------------------------------

    public const int MaxFolderNameLength = 100;   // Kat.Folders.Name is NVARCHAR(100)

    /// <summary>Every folder, flat. The tree is built on the client.</summary>
    public IReadOnlyList<Folder> ListFolders()
    {
        using var cn = new SqlConnection(_connectionString);
        return cn.Query<Folder>(
            "SELECT FolderId, ParentFolderId, Name FROM Kat.Folders ORDER BY Name;").ToList();
    }

    /// <summary>
    /// Creates a folder under <paramref name="parentFolderId"/> (null = top
    /// level) and returns its id. Fails if the parent no longer exists.
    /// </summary>
    public int CreateFolder(string name, int? parentFolderId, string machine)
    {
        name = NormalizeFolderName(name);

        using var cn = new SqlConnection(_connectionString);
        var id = cn.ExecuteScalar<int?>("""
            INSERT INTO Kat.Folders (ParentFolderId, Name, CreatedOn)
            OUTPUT INSERTED.FolderId
            SELECT @parentFolderId, @name, @machine
             WHERE @parentFolderId IS NULL
                OR EXISTS (SELECT 1 FROM Kat.Folders WHERE FolderId = @parentFolderId);
            """, new { parentFolderId, name, machine });

        return id ?? throw FolderGone();
    }

    public void RenameFolder(int folderId, string name)
    {
        name = NormalizeFolderName(name);

        using var cn = new SqlConnection(_connectionString);
        var affected = cn.Execute(
            "UPDATE Kat.Folders SET Name = @name WHERE FolderId = @folderId;", new { folderId, name });

        if (affected == 0) throw FolderGone();
    }

    /// <summary>
    /// Moves a folder (and everything in it) under <paramref name="newParentFolderId"/>,
    /// or to the top level when that is null. Refuses to move a folder into
    /// itself or one of its own subfolders - checked here, against the live
    /// tree, not only in the UI.
    /// </summary>
    public void MoveFolder(int folderId, int? newParentFolderId)
    {
        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        if (newParentFolderId is not null)
        {
            // Walk up from the proposed parent; meeting the folder being moved
            // means the move would make a cycle. MAXRECURSION 0 is safe because
            // the existing tree is acyclic - this check is what keeps it so.
            var wouldCycle = cn.ExecuteScalar<int>("""
                WITH Ancestors AS (
                    SELECT FolderId, ParentFolderId FROM Kat.Folders WHERE FolderId = @newParentFolderId
                    UNION ALL
                    SELECT f.FolderId, f.ParentFolderId
                      FROM Kat.Folders f
                      JOIN Ancestors a ON f.FolderId = a.ParentFolderId
                )
                SELECT COUNT(*) FROM Ancestors WHERE FolderId = @folderId
                OPTION (MAXRECURSION 0);
                """, new { folderId, newParentFolderId }, tx) > 0;

            if (wouldCycle)
                throw new InvalidOperationException("A folder cannot be moved into itself or one of its own subfolders.");

            var parentExists = cn.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Kat.Folders WHERE FolderId = @newParentFolderId;",
                new { newParentFolderId }, tx) > 0;
            if (!parentExists) throw FolderGone();
        }

        var affected = cn.Execute(
            "UPDATE Kat.Folders SET ParentFolderId = @newParentFolderId WHERE FolderId = @folderId;",
            new { folderId, newParentFolderId }, tx);
        if (affected == 0) throw FolderGone();

        tx.Commit();
    }

    /// <summary>
    /// Deletes a folder. Nothing inside it is lost: its notes and subfolders
    /// move up to its parent (or to Unfiled / the top level). Deleting a folder
    /// that is already gone is a no-op.
    /// </summary>
    public void DeleteFolder(int folderId)
    {
        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var folder = cn.QuerySingleOrDefault<Folder>(
            "SELECT FolderId, ParentFolderId, Name FROM Kat.Folders WHERE FolderId = @folderId;",
            new { folderId }, tx);
        if (folder is null)
        {
            tx.Commit();
            return;
        }

        var parentFolderId = folder.ParentFolderId;

        cn.Execute("UPDATE Kat.Folders SET ParentFolderId = @parentFolderId WHERE ParentFolderId = @folderId;",
            new { folderId, parentFolderId }, tx);

        if (parentFolderId is null)
            cn.Execute("DELETE FROM Kat.DevNoteFolders WHERE FolderId = @folderId;", new { folderId }, tx);
        else
            cn.Execute("UPDATE Kat.DevNoteFolders SET FolderId = @parentFolderId WHERE FolderId = @folderId;",
                new { folderId, parentFolderId }, tx);

        cn.Execute("DELETE FROM Kat.Folders WHERE FolderId = @folderId;", new { folderId }, tx);
        tx.Commit();
    }

    /// <summary>
    /// Files a note in a folder, or unfiles it when <paramref name="folderId"/>
    /// is null. Does not touch the note's row, so its <c>RowVer</c> - and any
    /// open, unsaved edit of it on either machine - is unaffected.
    /// </summary>
    public void MoveNote(int noteId, int? folderId)
    {
        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        cn.Execute("DELETE FROM Kat.DevNoteFolders WHERE NoteId = @noteId;", new { noteId }, tx);
        if (folderId is not null && !FileNote(cn, tx, noteId, folderId.Value))
            throw FolderGone();

        tx.Commit();
    }

    /// <summary>Inserts the note-to-folder link if the folder still exists. Returns whether it did.</summary>
    private static bool FileNote(SqlConnection cn, SqlTransaction tx, int noteId, int folderId) =>
        cn.Execute("""
            INSERT INTO Kat.DevNoteFolders (NoteId, FolderId)
            SELECT @noteId, @folderId
             WHERE EXISTS (SELECT 1 FROM Kat.Folders WHERE FolderId = @folderId);
            """, new { noteId, folderId }, tx) == 1;

    private static string NormalizeFolderName(string name) =>
        NormalizeName(name, MaxFolderNameLength, "A folder needs a name.");

    private static InvalidOperationException FolderGone() => new(
        "That folder no longer exists - it may have been deleted on the other machine. Refresh (F5) to update the list.");

    // ---------------------------------------------------------------------
    // Templates
    // ---------------------------------------------------------------------

    public const int MaxTemplateNameLength = 100;   // Kat.NoteTemplates.Name is NVARCHAR(100)

    public IReadOnlyList<NoteTemplate> ListTemplates()
    {
        using var cn = new SqlConnection(_connectionString);
        return cn.Query<NoteTemplate>(
            "SELECT TemplateId, Name, Content, EditedDate, EditedOn FROM Kat.NoteTemplates ORDER BY Name;").ToList();
    }

    /// <summary>
    /// Saves a template by name. An existing template of that name is replaced
    /// only when <paramref name="replace"/> is set - otherwise nothing is
    /// written and <see cref="TemplateSaveResult.NameTaken"/> lets the caller ask.
    /// The lookup and the write share a transaction, with the lookup holding
    /// its lock, so two saves of the same new name cannot both insert.
    /// </summary>
    public TemplateSaveResult SaveTemplate(string name, string content, string machine, bool replace)
    {
        name = NormalizeName(name, MaxTemplateNameLength, "A template needs a name.");
        content ??= string.Empty;

        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var existing = cn.ExecuteScalar<int?>(
            "SELECT TemplateId FROM Kat.NoteTemplates WITH (UPDLOCK, HOLDLOCK) WHERE Name = @name;",
            new { name }, tx);

        if (existing is { } id)
        {
            if (!replace)
            {
                tx.Commit();
                return TemplateSaveResult.NameTaken;
            }

            cn.Execute("""
                UPDATE Kat.NoteTemplates
                   SET Content = @content, EditedDate = SYSUTCDATETIME(), EditedOn = @machine
                 WHERE TemplateId = @id;
                """, new { id, content, machine }, tx);
            tx.Commit();
            return TemplateSaveResult.Replaced;
        }

        cn.Execute("""
            INSERT INTO Kat.NoteTemplates (Name, Content, CreatedOn, EditedOn)
            VALUES (@name, @content, @machine, @machine);
            """, new { name, content, machine }, tx);
        tx.Commit();
        return TemplateSaveResult.Created;
    }

    /// <summary>Renames a template. False if the new name is already taken.</summary>
    public bool RenameTemplate(int templateId, string name, string machine)
    {
        name = NormalizeName(name, MaxTemplateNameLength, "A template needs a name.");

        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var taken = cn.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM Kat.NoteTemplates WITH (UPDLOCK, HOLDLOCK) WHERE Name = @name AND TemplateId <> @templateId;",
            new { name, templateId }, tx) > 0;
        if (taken)
        {
            tx.Commit();
            return false;
        }

        cn.Execute("""
            UPDATE Kat.NoteTemplates
               SET Name = @name, EditedDate = SYSUTCDATETIME(), EditedOn = @machine
             WHERE TemplateId = @templateId;
            """, new { templateId, name, machine }, tx);
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Deletes a template outright. Unlike notes there is no soft delete:
    /// a template is a starting point, not a record, and the confirm prompt
    /// plus export cover the "oops".
    /// </summary>
    public void DeleteTemplate(int templateId)
    {
        using var cn = new SqlConnection(_connectionString);
        cn.Execute("DELETE FROM Kat.NoteTemplates WHERE TemplateId = @templateId;", new { templateId });
    }

    /// <summary>
    /// Finds the folder at <paramref name="path"/> (top level first), creating
    /// any part that is missing, and returns its id - so an imported note lands
    /// in the same folder structure it was exported from. Names are matched
    /// ignoring case, as the UI does. An empty path returns null (unfiled).
    /// </summary>
    public int? EnsureFolderPath(IReadOnlyList<string> path, string machine)
    {
        var names = path.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (names.Count == 0) return null;

        using var cn = new SqlConnection(_connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();

        var folders = cn.Query<Folder>(
            "SELECT FolderId, ParentFolderId, Name FROM Kat.Folders WITH (UPDLOCK, HOLDLOCK);",
            transaction: tx).ToList();

        int? parent = null;
        foreach (var raw in names)
        {
            var name = NormalizeName(raw, MaxFolderNameLength, "A folder needs a name.");
            var match = folders.FirstOrDefault(f =>
                f.ParentFolderId == parent && string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase));

            if (match is null)
            {
                var id = cn.ExecuteScalar<int>("""
                    INSERT INTO Kat.Folders (ParentFolderId, Name, CreatedOn)
                    OUTPUT INSERTED.FolderId
                    VALUES (@parent, @name, @machine);
                    """, new { parent, name, machine }, tx);
                match = new Folder { FolderId = id, ParentFolderId = parent, Name = name };
                folders.Add(match);
            }

            parent = match.FolderId;
        }

        tx.Commit();
        return parent;
    }

    private static string NormalizeName(string name, int maxLength, string emptyMessage)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0) throw new ArgumentException(emptyMessage, nameof(name));
        return name.Length > maxLength ? name[..maxLength] : name;
    }

    private static bool LiveRowExists(SqlConnection cn, int noteId) =>
        cn.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM Kat.DevNotes WHERE NoteId = @noteId AND IsDeleted = 0;",
            new { noteId }) > 0;

    /// <summary>
    /// Full replace of a note's tag set - at this volume there is no reason to
    /// diff. Runs inside the caller's transaction so a note write and its tags
    /// commit together, or not at all.
    /// </summary>
    private static void ReplaceTags(SqlConnection cn, SqlTransaction tx, int noteId, IEnumerable<string>? tags)
    {
        cn.Execute("DELETE FROM Kat.DevNoteTags WHERE NoteId = @noteId;", new { noteId }, tx);

        var names = NormalizeTags(tags);
        if (names.Count == 0) return;

        foreach (var name in names)
        {
            cn.Execute("""
                INSERT INTO Kat.Tags (Name)
                SELECT @name
                 WHERE NOT EXISTS (SELECT 1 FROM Kat.Tags WHERE Name = @name);
                """, new { name }, tx);
        }

        var tagIds = cn.Query<int>("SELECT TagId FROM Kat.Tags WHERE Name IN @names;", new { names }, tx);
        cn.Execute(
            "INSERT INTO Kat.DevNoteTags (NoteId, TagId) VALUES (@noteId, @tagId);",
            tagIds.Select(tagId => new { noteId, tagId }),
            tx);
    }

    /// <summary>
    /// Lower-cased and length-clamped in application code rather than relying on
    /// the database to fold case: the client database may be case-sensitive even
    /// though the SQL Server container used for testing is not.
    /// </summary>
    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags) =>
        (tags ?? Array.Empty<string>())
            .Select(t => t?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(t => t.Length > 0)
            .Select(t => t.Length > MaxTagLength ? t[..MaxTagLength] : t)
            .Distinct()
            .ToList();

    private static string? NormalizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var normalized = tag.Trim().ToLowerInvariant();
        return normalized.Length > MaxTagLength ? normalized[..MaxTagLength] : normalized;
    }
}