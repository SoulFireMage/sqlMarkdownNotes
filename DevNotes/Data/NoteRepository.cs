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
    /// change when the list does.
    /// </summary>
    public IReadOnlyList<NoteSummary> List(string? query, string? tag)
    {
        var terms = ParseSearchTerms(query);
        var parameters = new DynamicParameters();
        parameters.Add("tag", NormalizeTag(tag));

        var sql = new StringBuilder("""
            SELECT n.NoteId, n.Title, n.EditedDate, n.EditedOn
              FROM Kat.DevNotes n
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
            SELECT NoteId, Title, Content, CreatedDate, CreatedOn, EditedDate, EditedOn, RowVer
              FROM Kat.DevNotes
             WHERE NoteId = @noteId AND IsDeleted = 0;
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

    /// <summary>Inserts a new note and its tags in one transaction. Returns the new NoteId.</summary>
    public int Create(string title, string content, string machine, IEnumerable<string> tags)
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