# DevNotes — Build Plan

A SQL-backed markdown notepad with live split-pane preview. Two machines, sequential use, no login. Written to be executed by a developer or coding agent from scratch.

---

## 0. Non-negotiable constraints

**Read this section before making any design decision. These are settled, not open questions.**

| Constraint | Detail |
|---|---|
| **SQL authentication only** | Integrated auth / `Integrated Security=SSPI` is **impossible** here — no shared domain between the remote developer and the client network. Access is via VPN + Horizon virtual desktop. Do not propose, default to, or fall back on integrated auth. |
| **Credentials must be encrypted at rest** | DPAPI, `CurrentUser` scope. Never plaintext, never in `app.config`, never in source control. |
| **Target** | Windows 11 only. .NET 8, WPF. No cross-platform concern. |
| **Schema** | SQL schema is `Kat`, main table is `Kat.DevNotes`. Not `dbo`. |
| **Attribution is by machine, not user** | `Environment.MachineName`. No login screen, no users table, no auth in the app itself. |
| **Concurrency model** | Sequential handoff between two trusted authors. Optimistic concurrency via `ROWVERSION`. No locking, no merge UI. |
| **Scope discipline** | Phase 1 must be shippable and useful on its own. Do not build Phase 2/3 items early. |

---

## 1. Project setup

```powershell
dotnet new wpf -n DevNotes -f net8.0-windows
cd DevNotes
dotnet add package Microsoft.Data.SqlClient
dotnet add package Dapper
dotnet add package Markdig
dotnet add package Microsoft.Web.WebView2
dotnet add package System.Security.Cryptography.ProtectedData
```

**Two package notes that will otherwise cost you an hour:**

- `ProtectedData` is **not** in the .NET 8 base class library. It needs that NuGet package explicitly, and it is Windows-only. On .NET Framework it was built in; that memory will mislead you here.
- Use `Microsoft.Data.SqlClient`, not the legacy `System.Data.SqlClient`. It defaults `Encrypt=True`, which matters for the connection string below.

Confirm `DevNotes.csproj` contains `<TargetFramework>net8.0-windows</TargetFramework>` and `<UseWPF>true</UseWPF>`.

---

## 2. Solution structure

```
DevNotes/
├── App.xaml / App.xaml.cs
├── MainWindow.xaml / .cs          — shell, three-column grid
├── ConnectionDialog.xaml / .cs    — first-run credential entry
├── Data/
│   ├── Schema.cs                  — DDL bootstrap + version check
│   ├── NoteRepository.cs          — all queries
│   └── Note.cs, NoteSummary.cs    — POCOs
├── Config/
│   └── ConnectionStore.cs         — DPAPI protect/unprotect
├── Rendering/
│   ├── MarkdownRenderer.cs        — Markdig pipeline + HTML template
│   └── preview.css                — preview pane styling (embedded resource)
└── Theme/
    └── Palette.xaml               — brushes
```

---

## 3. Credentials

### Connection string shape

```
Server=<host>;Database=<db>;User Id=<user>;Password=<pw>;Encrypt=True;TrustServerCertificate=True;
```

`TrustServerCertificate=True` is likely required — a small-shop private-cloud SQL Server will usually have a self-signed certificate. If the connection fails with a certificate-chain error, this is why.

### Storage

```csharp
// ConnectionStore.cs
private static readonly string ConfigPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "DevNotes", "connection.dat");

public static void Save(string connectionString)
{
    Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
    var cipher = ProtectedData.Protect(
        Encoding.UTF8.GetBytes(connectionString),
        optionalEntropy: null,
        scope: DataProtectionScope.CurrentUser);
    File.WriteAllBytes(ConfigPath, cipher);
}

public static string? Load()
{
    if (!File.Exists(ConfigPath)) return null;
    try
    {
        var plain = ProtectedData.Unprotect(
            File.ReadAllBytes(ConfigPath), null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }
    catch (CryptographicException)
    {
        return null;   // profile changed or file corrupt — re-prompt
    }
}
```

`DataProtectionScope.CurrentUser` keys the blob to the Windows user profile on that machine. Copied elsewhere it is inert. Each machine therefore does its own first-run setup — this is correct and intended, not a bug to work around.

### First-run flow

1. `ConnectionStore.Load()` returns null → show `ConnectionDialog`.
2. Dialog collects server / database / user / password.
3. **Test the connection before saving** — open a `SqlConnection`, run `SELECT 1`, report the actual exception message on failure.
4. On success, `Save()`, then proceed to schema bootstrap.
5. Provide a File → Reconfigure Connection menu item that re-runs this.

---

## 4. Schema

All DDL is idempotent and runs on every startup.

```sql
-- Schema. CREATE SCHEMA must be the first statement in its batch,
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
GO

UPDATE Kat.SchemaVersion SET Version = 1 WHERE Version < 1;
```

### Bootstrap implementation notes

- **`GO` is not T-SQL** — it is a batch separator understood by SSMS and `sqlcmd`, not by `SqlCommand`. Either split the script on `GO` in code before executing each batch, or issue each block as a separate `Execute` call. An agent that pastes the whole script into one `ExecuteNonQuery` will get a syntax error.
- Keep the migration runner even at version 1. Adding a column later should be appending a numbered block, not a manual production job.
- Dapper executes DDL perfectly well via `connection.Execute(sql)` — there is no need for a separate mechanism.

### Field rationale

- `CreatedOn` / `EditedOn` store `Environment.MachineName` — provenance of origin (home box vs VDI), which is the question actually being asked. No users, no auth.
- Timestamps are UTC (`SYSUTCDATETIME()`), converted to local for display only.
- `IsDeleted` soft-delete. At this volume nothing should ever be physically removed.
- `RowVer` is maintained automatically by SQL Server on every update. It is the staleness guard — see §6.

---

## 5. Data layer

`NoteRepository.cs` — every method opens its own connection (`using var cn = new SqlConnection(cs)`). At this volume connection pooling handles it; do not build a connection manager.

```csharp
IReadOnlyList<NoteSummary> List(string? query, string? tag);
Note                       Get(int noteId);
int                        Create(string title, string content, string machine, IEnumerable<string> tags);
SaveResult                 Update(int noteId, string title, string content, string machine,
                                  byte[] rowVer, IEnumerable<string> tags);
SaveResult                 SoftDelete(int noteId, byte[] rowVer);
IReadOnlyList<string>      ListTags();
```

**`ROWVERSION` maps to `byte[]` (8 bytes) in .NET.** Dapper handles this if the POCO property is `byte[]`. Pass it back as a parameter and SQL Server compares it as `varbinary(8)`.

`SaveResult` is an enum: `Saved`, `Conflict`, `NotFound`.

**Tag writes** happen in the same transaction as the note write: upsert each tag name into `Kat.Tags`, delete all `Kat.DevNoteTags` rows for the note, insert the current set. Simple full-replace — at this volume there is no reason to diff.

---

## 6. Save path and the staleness guard

The real failure mode is not simultaneous editing. It is opening a note on the VDI on Monday, leaving it open, the note being edited from the other machine on Wednesday, and a Friday save silently destroying Wednesday's work.

```sql
UPDATE Kat.DevNotes
   SET Title = @Title,
       Content = @Content,
       EditedDate = SYSUTCDATETIME(),
       EditedOn = @Machine
 WHERE NoteId = @NoteId
   AND IsDeleted = 0
   AND RowVer = @RowVerLoaded;
```

Branch on rows affected:

- **1** → saved. Re-read the new `RowVer` (`SELECT RowVer FROM Kat.DevNotes WHERE NoteId = @NoteId`) into the in-memory note, or the *next* save will falsely report a conflict.
- **0** → either changed since load, or deleted. Query the row to distinguish. If changed, show a dialog naming the machine and time:

  > *"This note was edited on `LAPTOP-XYZ` at `14:32` since you opened it."*
  > **Reload (discard my changes)** · **Overwrite theirs** · **Save as new note**

The third option is the escape hatch that guarantees nobody ever loses work. Include it.

**Do not auto-retry a conflicted save.** Silently retrying is exactly the clobber this mechanism exists to prevent.

---

## 7. UI

### Layout

```
┌─────────────────────────────────────────────────┐
│ Toolbar: New | Save | [search] | [tag filter]   │
├──────────┬──────────────────┬───────────────────┤
│ Note     │  Source          │  Preview          │
│ list     │  (TextBox)       │  (WebView2)       │
├──────────┴──────────────────┴───────────────────┤
│ Status: machine | created | last edited         │
└─────────────────────────────────────────────────┘
```

Three-column `Grid`, `GridSplitter` between each. Persist column widths and window geometry to user settings.

The source `TextBox` needs `AcceptsReturn="True"`, `AcceptsTab="True"`, `TextWrapping="Wrap"`, `VerticalScrollBarVisibility="Auto"`.

### WebView2 — the three traps

**1. Initialisation is asynchronous.** `CoreWebView2` is null until `await webView.EnsureCoreWebView2Async()` completes. Rendering from the constructor, or from `Loaded` without awaiting, produces a null-reference that reads as mysterious. Set an `_isWebViewReady` flag and queue the first render until it is set.

**2. Debounce the render.** Wire a `DispatcherTimer` (~300ms): reset on `TextChanged`, render when it fires. Rendering per keystroke is visibly sluggish and thrashes the scroll position.

**3. `NavigateToString` resets scroll to top.** Before re-rendering, capture position; after load, restore it:

```csharp
var top = await webView.ExecuteScriptAsync("document.documentElement.scrollTop");
// ... NavigateToString(html) ... await NavigationCompleted ...
await webView.ExecuteScriptAsync($"document.documentElement.scrollTop={top};");
```

This is good enough. **True source↔preview scroll sync is explicitly out of scope** — it is a rabbit hole and Phase 3 at best.

### Markdown rendering

```csharp
var pipeline = new MarkdownPipelineBuilder()
    .UseAdvancedExtensions()
    .DisableHtml()          // see note below
    .Build();
var body = Markdown.ToHtml(source, pipeline);
```

`DisableHtml()` prevents raw HTML (and therefore script) in note content from executing in the WebView. With two trusted authors the risk is near zero, but it costs nothing and removes the question. Wrap `body` in an HTML template with `preview.css` inlined in a `<style>` block.

---

## 8. Search and tags

```sql
SELECT n.NoteId, n.Title, n.EditedDate, n.EditedOn
  FROM Kat.DevNotes n
 WHERE n.IsDeleted = 0
   AND (@q IS NULL OR n.Title LIKE '%' + @q + '%' OR n.Content LIKE '%' + @q + '%')
   AND (@tag IS NULL OR EXISTS (
        SELECT 1 FROM Kat.DevNoteTags nt
          JOIN Kat.Tags t ON t.TagId = nt.TagId
         WHERE nt.NoteId = n.NoteId AND t.Name = @tag))
 ORDER BY n.EditedDate DESC;
```

A leading-wildcard `LIKE` cannot use an index, so this is a table scan. **That is fine and deliberate** — scanning a few hundred rows is sub-millisecond, and the expected five-year volume is in the low hundreds. Do not build full-text indexing. If volume ever genuinely surprises, `CONTAINS`/`FREETEXT` on a full-text index is the upgrade path.

Debounce the search box the same way as the preview, ~250ms.

**Tag entry:** a comma-separated text box on the note. Split, trim, drop empties, lowercase for matching. Autocomplete is Phase 3.

---

## 9. Styling

**Cheap — do it in Phase 2:**
- `Theme/Palette.xaml` as a `ResourceDictionary` of brushes; reference via `{DynamicResource}` so the palette can be swapped at runtime.
- The preview pane's appearance is **CSS, not XAML** — `preview.css`, embedded in the HTML template. Independent of WPF theming and far easier to iterate on.
- Generate the CSS colour values from the same palette the XAML brushes use, so the two panes stay in step.

**Skip — disproportionate effort:**
- Custom window chrome (the `WindowChrome` class, non-client hit-testing, snap/maximise/DPI behaviour by hand).
- Wholesale retemplating of WPF controls. Default templates resist partial restyling; changing one detail often means replacing the entire template.

Standard window chrome, custom palette. An afternoon.

---

## 10. Build order and acceptance criteria

### Phase 1 — Shippable

| # | Task | Done when |
|---|---|---|
| 1 | Project scaffold, packages, three-column grid with splitters | Window opens, panes resize, widths persist across restart |
| 2 | `ConnectionDialog` + `ConnectionStore` | Fresh machine prompts once; bad credentials show the real error; restart does not re-prompt |
| 3 | `Schema.cs` bootstrap | Running against an empty database creates `Kat` schema and all four tables; running twice more is a no-op with no error |
| 4 | `NoteRepository` create / get / list | A note round-trips: create, restart app, reopen, content identical |
| 5 | WebView2 + Markdig render, debounced | Typing shows rendered output ~300ms after stopping; scroll position holds across re-render |
| 6 | Save with `RowVer` check + conflict dialog | Manually `UPDATE` the row in SSMS while a note is open, then save — the conflict dialog appears with the correct machine and time, and all three buttons behave |
| 7 | Machine name + timestamps in status bar | Status bar shows machine of last edit and local-time timestamps |

**Stop here and use it for a fortnight before starting Phase 2.**

### Phase 2 — Comfortable
8. Search box (debounced) · 9. Tag entry and filter · 10. Soft delete + view-deleted · 11. Palette and `preview.css`

### Phase 3 — Only if actually wanted
12. `Kat.DevNoteHistory` insert-only version table · 13. Tag autocomplete · 14. Source↔preview scroll sync · 15. AvalonEdit for markdown syntax highlighting in the source pane

---

## 11. Local test database

**Build and verify against a throwaway container first. Do not develop against the client's server.**

```bash
docker run -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=<throwaway-password>" \
  -p 1433:1433 --name temp-sql \
  -d mcr.microsoft.com/mssql/server:2022-latest
```

Then create the database the app expects (the container starts with system databases only):

```bash
docker exec -it temp-sql /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P "<throwaway-password>" -C \
  -Q "CREATE DATABASE DevNotes"
```

`-C` is `--trust-server-certificate`; newer `sqlcmd` in `mssql-tools18` refuses the connection without it. Note the path is `mssql-tools18`, not `mssql-tools` — older guides give the latter and it no longer exists in current images.

Test connection string:

```
Server=localhost,1433;Database=DevNotes;User Id=sa;Password=<throwaway>;Encrypt=True;TrustServerCertificate=True;
```

### What this proves, and what it doesn't

**Proves:** schema bootstrap, all CRUD, the `ROWVERSION` conflict path, tag joins, search. Everything in Phase 1 tasks 3–7. `ROWVERSION`, `DATETIME2`, `SYSUTCDATETIME()` and `NVARCHAR(MAX)` behave identically on Linux containers and Windows SQL Server.

**Two things it will not catch:**

1. **Permissions.** The container's `sa` is sysadmin, so `CREATE SCHEMA` and `CREATE TABLE` always succeed. The SQL login on the client server may well *not* have DDL rights. The bootstrap can therefore pass locally and fail on first real run. Before deploying, confirm the client login can create a schema and tables in the target database — or have the DDL run once manually by someone who can, and make the app's bootstrap detect-and-report rather than assume it can create.

2. **Collation.** The container defaults to `SQL_Latin1_General_CP1_CI_AS` (case-insensitive). If the client database is case-*sensitive*, tag matching and `LIKE` searches will behave differently there than in testing. Check `SELECT DATABASEPROPERTYEX('<db>','Collation')` on the client server and, if it differs, lowercase tag names in application code rather than relying on the database to fold case.

### Teardown

```bash
docker stop temp-sql && docker rm temp-sql
```

No volume is mounted above, so the data dies with the container — which is what you want for a test target. Add `-v sqldata:/var/opt/mssql` if you'd rather it survived restarts.

---

## 12. Pre-flight check

Confirm before writing code: **both machines can reach the SQL Server** — the Horizon/VPN path from the remote side, and whatever route the other machine uses. The entire premise depends on it. Test with a bare `SELECT 1` from each box first.
