***Deepseek 4.1 in Cline experiment***

# DevNotes - build notes

Phase 1 of `mutual-notepad-plan.md`, implemented. Phase 2 and 3 items were
deliberately **not** started (constraint 7: scope discipline).

## Run it

```powershell
cd DevNotes
dotnet run
```

First start shows the connection dialog. Against the throwaway container that is
already running on this machine:

| Field | Value |
|---|---|
| SQL Server | `localhost,1433` |
| Database | `DevNotes` |
| SQL login | `sa` |
| Password | the container's `MSSQL_SA_PASSWORD` |

The password is deliberately not written down here - it is whatever was passed to
the container when it was created, and this repo is public. Ask Docker for it:

```powershell
docker inspect temp-sql --format '{{json .Config.Env}}'
```

`Encrypt=True;TrustServerCertificate=True` is applied for you. Saved connections
live in `%LOCALAPPDATA%\DevNotes\connection.dat` - one DPAPI (`CurrentUser`)
protected blob holding the whole book, so the password is never written in plain
text and never leaves that file.

## Connections

`File -> Connections...` opens the connection manager. The active target is also
shown in the status bar (`localhost,1433\DevNotes`) so it is always clear which
database the notes are coming from.

- Multiple named profiles, with New / Edit / Duplicate / Delete / Test and
  *Use this connection*. Editing reuses the same form as first run, which tests
  the connection before it will save.
- The profile list never shows a password - only "stored, encrypted" - and the
  active profile is marked `●`.
- **Switching is guarded.** The schema is bootstrapped against the new target
  first and only then is the repository swapped, so a wrong password or a missing
  database is reported and the running connection keeps working. The active
  profile in the stored book is updated *only after* a switch succeeds, so a
  profile that cannot connect is never left marked active.
- The active profile cannot be deleted, and the last remaining profile cannot be
  deleted at all.
- Every change is written as it is made - there is no Save button and nothing to
  lose by closing the dialog.
- Per-profile history (last used, last successful test, last error) is kept for
  diagnosis; the error text is the real `SqlException` message.

A file written by an earlier build held a bare connection string. It is detected
on load and wrapped into a single profile named `Default`, so an existing setup
keeps working without re-entering anything.

## Opening .md files, and working without a database

DevNotes takes a file on the command line, so it can be the default app for
`.md` files:

```powershell
DevNotes.exe "C:\work\plan.md"
```

To open `.md` files with it on double-click: right-click any `.md` file ->
*Open with* -> *Choose another app* -> *Choose an app on your PC* -> browse to
`DevNotes.exe` -> tick *Always*. After a build the exe is in
`DevNotes\bin\Debug\net11.0-windows\` (or `Release`); for a copy that does not move
when you rebuild, `dotnet publish -c Release -o C:\Tools\DevNotes` and point
*Open with* at `C:\Tools\DevNotes\DevNotes.exe`.

What happens when a file is opened:

- It opens in the editor and preview as a **new, unsaved note**, titled after the
  file name (`plan.md` -> `plan`). The text is taken exactly as it is, front matter
  included.
- **Nothing is written to the database.** Pressing **Save** (or Ctrl+S) while
  connected is what makes it an ordinary note, filed in the selected folder.
  From then on it is a database note; the file is left alone.
- Until then it is a file document: **File -> Save to file** (Ctrl+Shift+S) writes
  it back to the same file - UTF-8, keeping the file's own byte-order mark (or
  lack of one) and line endings. *Save to file as...* picks a new name.
  The same save is one click away at the right of the toolbar: **Save: name.md**,
  with the file's folder beside it (hover for the full path). It shows only while
  the document is a file, follows links and Back/Forward to whichever file is
  open, gains a • when there are unsaved changes, and disappears once the text is
  saved to the database.
- Leaving it with unsaved changes (another note, New, closing) offers to save
  **to the file**, never to the database.
- **File -> Open file...** (Ctrl+O) does the same from inside the app.

**Without a database.** DevNotes no longer needs one to start:

- Started with a file and no saved connection: it opens straight away as a plain
  editor - no connection dialog.
- The saved connection cannot be reached: the error now offers *Cancel: work
  without a database* instead of closing. (An unreachable server still takes up to
  the 15 s connect timeout before that message appears.)
- The first-run connection dialog can be cancelled to the same effect.

Offline, the note list, folders, Save, Refresh, Find, templates and import are
disabled and the title bar says *(not connected)*. The editor, preview, formatting
toolbar, Export note and Copy for Claude all work, and **Ctrl+S saves to a file**.
*File -> Connections...* connects later; an open file stays open, and Save then
adds it to that database.

**One window.** Double-clicking a file while DevNotes is open opens it in that
window (with the usual offer to save unsaved changes first) and brings the window
forward; the new launch exits before connecting to anything. The hand-off is a
named pipe that only the same Windows user, in the same session, can reach. If a
dialog is open in the running window the file waits until it closes. Starting
DevNotes *without* a file still opens a separate window, e.g. for another
connection; the first window opened is the one that receives files, and another
takes over when it closes.

**Links in the preview.** Clicking a link to a `.md` file opens it the same way a
double-click does - unsaved, nothing written to the database. Relative links
(`views/KAT.AssetAttributes.md`, `../README.md`, `%20` and all) resolve against the
folder of the open file, so a folder of docs that link to each other can be
browsed; `#heading` on the end scrolls to it, and a link to a folder opens its
`README.md`. The **◀ ▶** toolbar arrows (also Alt+Left / Alt+Right, View -> Back /
Forward, and the mouse's back / forward buttons) retrace followed links; following
a new link clears Forward, as in a browser. The mouse buttons are caught by the
preview itself: left to the browser control they walked its own history of old
rendered pages, which the app no longer drove - links stopped working until a
restart. Any such history move is now cancelled and treated as Back. `http(s)` and
`mailto` links open in the browser. Anything else - a `.sql`, `.bat`, `.exe` - is
not opened: a click in a preview should never run a file. Relative links cannot be
followed from a database note, since it has no folder to resolve them against.

## Diagnostics log

Errors are written to `%LOCALAPPDATA%\DevNotes\Logs\devnotes-yyyyMMdd.log` -
one plain-text file per day, kept for 14 days. Each entry has the full exception
(type, stack trace, inner exceptions), not just the message the dialog shows, and
every error dialog says where the file is.

- Logged: startup and each connection attempt, connection/schema failures,
  failed connection tests, preview (WebView2) failures, every error the main
  window reports, and anything unhandled - UI thread, background threads and
  unobserved tasks.
- Never logged: passwords or connection strings. Targets are identified as
  `server\database` (`ConnectionProfile.Describe()`). Keep it that way - the log
  is not encrypted.
- Logging never throws; a log that cannot be written is skipped silently.

## What is here

- `Data/Schema.cs` - idempotent DDL bootstrap, split on `GO` (which is not
  T-SQL) and executed batch by batch, plus a numbered migration block list.
- `Data/NoteRepository.cs` - all queries; `ROWVERSION` compare on every write.
- `MainWindow` - three panes with splitters, debounced (`300ms`) WebView2
  preview with scroll preservation, `RowVer` save path, conflict dialog with all
  three actions, status bar showing machine + local timestamps.
- `ConflictDialog` - reload / overwrite / save-as-new. Not in the plan's file
  list, but section 6 asks for three buttons and a message naming the other
  machine, which a MessageBox cannot express clearly.

## The preview

`Ctrl+E`, the toolbar **Editor pane** toggle, or **View -> Show editor pane**
hides the title and markdown editor, leaving the note list and the rendered
note - a read-only view of the output. The editor's width goes to the preview
rather than to the list, and the hidden pane is collapsed outright so its text
boxes are not tab stops either. The choice is remembered between sessions, and
the split you had chosen is kept for when you show the editor again.

The reverse is `Ctrl+P`, **Preview pane**, or **View -> Show preview pane**:
hide the rendered preview and read just the raw markdown, full width. One of
the two is always shown - hiding the editor while the preview is hidden brings
the preview back. While hidden, the preview is not rendered at all; it catches
up when shown.

Code blocks are syntax highlighted. `highlight.js` (BSD-3-Clause, vendored in
`Rendering/`) is applied to the rendered preview, in the GitHub light theme,
which is in step with `Theme/Palette.xaml`.

Two implementation notes worth knowing:

- The highlighter is **injected** via
  `CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync`, not inlined into the
  HTML like the CSS is. Minified JavaScript contains the literal sequences
  `<!--` and `<script`, which can derail the HTML parser inside an inline
  `<script>` block. Injecting it also avoids re-sending 130 KB on every debounced
  re-render.
- Everything ships in the assembly. There is no CDN reference, because the client
  site is reached over VPN and Horizon and may have no internet at all.
  `highlight.min.js` is the common language bundle; the PowerShell grammar is not
  in it, so `highlight-powershell.min.js` is appended.

**Mermaid diagrams.** A ` ```mermaid ` block is drawn as a diagram - flowcharts,
sequence, ER, class, state, Gantt and the rest. Mermaid 12.4.1 (MIT) is vendored in
`Rendering/vendor/`. At 5.7 MB it is too big to inject into every render the way
the highlighter is (and `NavigateToString` caps a page at 2 MB), so it is copied
next to the exe and served from disk through a WebView2 virtual host
(`https://devnotes-assets.example/`, `MarkdownRenderer.AssetHost`). A note only
loads it if it has a diagram, so other notes render as fast as before. Labels are
rendered with Mermaid's `strict` security level (no script, no click handlers). A
diagram with a syntax error shows Mermaid's error marker rather than breaking the
preview. If the `vendor` folder is missing, diagrams fall back to showing as code.
The markdown itself is untouched: Export, Copy for Claude and GitHub all still see
the ` ```mermaid ` source.

**Front matter.** A `---` block at the very top of a note (YAML front matter, as
in the KAT docs: `object:`, `type:`, `status:` ...) is shown as a small property
card instead of being read as markdown, where it became one huge heading.
`key: value` lines, `[a, b]` lists and `- item` lists are laid out; anything more
complex is shown as written in a monospace box. Only the preview changes: the
source, exports and Copy for Claude keep the block exactly as written
(`Rendering/FrontMatter.cs`). A `---` anywhere else is still a horizontal rule.

**Inline HTML.** As on GitHub, simple formatting tags render: `<br>`, `<ul>`/`<ol>`/`<li>`
(handy inside table cells, where markdown lists cannot go), `<b>`, `<i>`, `<sub>`,
`<sup>`, `<kbd>`, `<details>`/`<summary>` and similar. Only bare tags are allowed:
a tag with any attribute, and anything like `<script>`, `<img>`, `<a>` or `<input>`,
is shown as literal text, so a note can never run script in the preview
(`Rendering/SafeHtml.cs`). `<!-- comments -->` are hidden.

## Search and refresh

- **Find in this note** (`Ctrl+F`, or **View -> Find in this note**) opens a bar
  above the panes and searches the editor and the preview together. The editor
  selects its current match. The preview highlights every match, with the
  current one in orange; the page itself is not changed, so links and checkboxes
  keep working. `Enter` / `F3` goes to the next match, `Shift+Enter` /
  `Shift+F3` to the previous one, and `Esc` closes the bar. Text you have
  selected becomes the search. The two panes count separately ("Editor: 2 of 5 ·
  Preview: 2 of 4"), because markdown and rendered text differ (link targets,
  `**` markers). A hidden pane is not searched.
- **Right-click in the preview** offers Copy (with formatting, as `Ctrl+C`
  does), Select all and Find in note, instead of the browser's own menu.
- **Search** (`Ctrl+Shift+F`, or **View -> Find notes**) sits at the top of the note
  list and filters it as you type (250ms debounce, as the plan specifies).
  Every word must appear in the title or body, in any order; `"quoted text"` is
  an exact phrase. `Enter` searches immediately, `Down` moves into the results,
  `Esc` clears. Characters such as `_`, `%` and `[` match literally, so
  `user_id` and `[dbo]` find what they say. Matching is case- and
  accent-insensitive via an explicit collation, so a case-sensitive client
  database behaves the same as the container. Filtering never closes the open
  note; the count line says when the open note is not among the results.
- **Refresh** (`F5`, the toolbar button, or **View -> Refresh from server**)
  re-reads the list, honouring the search, and re-reads the open note. Nothing
  is pushed from the other machine, so the status bar shows when the list was
  last refreshed. Refresh never discards unsaved work:
  - the open note unchanged on the server - nothing happens, and the caret
    and preview stay where they are;
  - changed on the server, no local edits - the new version is taken, keeping
    the caret and scroll position;
  - changed on the server **with** local edits - the save-conflict dialog
    (reload / overwrite / save as new / cancel) appears now, instead of at
    the next save;
  - deleted on the server - you are told; unsaved text is kept, so saving it
    offers to keep it as a new note.

Search returns a flat, filtered list of summaries and knows nothing about how
the list pane presents them. A later category/tag tree can be built on the
client from the same result, with matching branches expanded, and the search
itself does not need to change. The note on that is in the code review.

Still deferred to Phase 2 by design: tag entry and filter UI, soft-delete UI,
palette-driven CSS. `List` already takes a tag parameter, so a tag filter is a
UI-only change. `NoteRepository.SoftDelete` and `ListTags` are implemented but
not yet called from the UI.

## Folders

The list pane is split: a folder tree above, the notes in the selected folder
below (the split is draggable and remembered).

- **All notes** lists everything; **Unfiled** lists notes in no folder. A
  folder lists its own notes *and* its subfolders' notes, so a topic includes
  its subtopics. The number beside each folder is that count.
- **Search is scoped to the selected folder**, and the counts follow the search,
  so with "All notes" selected the tree shows where the matches are.
- **+ New** (or **File -> New Folder...**) creates a folder inside the selected
  one. Right-click a folder for new / rename (`F2`) / move to top level /
  delete (`Del`). Sibling folders cannot share a name.
- **Filing a note:** drag it from the list onto a folder (or onto Unfiled), or
  right-click it -> **Move to folder**. Drag a folder onto another to nest it,
  or onto "All notes" to make it top-level. A folder cannot be dropped into
  itself; the server checks that too, not just the UI.
- A new note is filed in the folder selected when you started it (the status
  bar says where). Conflict "save as new" files the copy beside the original.
- **Deleting a folder never deletes notes.** Its notes and subfolders move up
  to its parent (or to Unfiled / the top level).

Design notes:

- The note-to-folder link is its own table, `Kat.DevNoteFolders`, not a column
  on `Kat.DevNotes`. Filing a note therefore does not change its `RowVer`:
  moving a note on one machine never makes the other machine's next save of it
  report a conflict, and there is no `ALTER` of the main table.
- The tree is built on the client from the same `List` result as before (each
  summary now carries `FolderId`), as the search design anticipated. Picking a
  folder is instant - no round trip.
- Folder edits are last-writer-wins with no `RowVer`; with two sequential
  authors that is enough. Operations that hit a folder deleted on the other
  machine say so and ask for a refresh; a new note whose folder vanished is
  saved unfiled rather than failing the save.

### Schema versions 2 and 3 - read before deploying

Folders bump the schema to **version 2** and templates to **version 3**
(three new tables between them; nothing existing is altered).

1. **Every copy of the app must be updated.** The first time the new build
   connects, it upgrades the database, after which an *old* build refuses to
   open it ("the database is at schema version 3 but this build only
   understands version 1"). Update both machines together.
2. **DDL rights.** As with version 1, the tables are only created if missing.
   If the client login cannot create tables, have someone who can run this
   once (it is the `Schema.cs` migration block, and safe to re-run):

```sql
IF OBJECT_ID('Kat.Folders') IS NULL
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
IF OBJECT_ID('Kat.DevNoteFolders') IS NULL
BEGIN
    CREATE TABLE Kat.DevNoteFolders (
        NoteId   INT NOT NULL CONSTRAINT PK_DevNoteFolders PRIMARY KEY
                              CONSTRAINT FK_DevNoteFolders_Note REFERENCES Kat.DevNotes(NoteId),
        FolderId INT NOT NULL CONSTRAINT FK_DevNoteFolders_Folder REFERENCES Kat.Folders(FolderId)
    );
    CREATE INDEX IX_DevNoteFolders_FolderId ON Kat.DevNoteFolders (FolderId);
END;
UPDATE Kat.SchemaVersion SET Version = 2 WHERE Version < 2;

IF OBJECT_ID('Kat.NoteTemplates') IS NULL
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
```

Rolling back (only while the feature is unused - these drop data):

- to version 2: `DROP TABLE Kat.NoteTemplates; UPDATE Kat.SchemaVersion SET Version = 2;`
- to version 1: also `DROP TABLE Kat.DevNoteFolders; DROP TABLE Kat.Folders; UPDATE Kat.SchemaVersion SET Version = 1;`

## Formatting toolbar

A strip above the markdown editor: select text, click to format. It writes
ordinary markdown into the source - nothing is hidden - and every click is a
single `Ctrl+Z`.

| Control | Does | Shortcut |
|---|---|---|
| Type picker | Normal text / Heading 1-3 for the current line(s); follows the caret | `Ctrl+0` - `Ctrl+3` |
| **B** / *I* / ~~S~~ | Bold / italic / strikethrough | `Ctrl+B` / `Ctrl+I` |
| `</>` | Inline code | |
| `•≡` `1.` `☐` | Bulleted / numbered / task list | |
| `❝` | Quote | |
| `{ }` `▾` | Fenced code block; `▾` picks the language (default `sql`, remembered) | |
| `☑` | Tick / untick the task(s) on the selected lines; on plain lines, makes them tasks | `Ctrl+Enter` |
| Link / Table / ― | Link (selected text becomes the link text), a 2-column table, a horizontal rule | `Ctrl+K` (link) |
| Date | Today's date, `yyyy-MM-dd` | `Ctrl+;` |

- Inline formats **toggle**: bold on bold text removes it, whether or not the
  `**` markers are inside the selection. Bold and italic combine (`***x***`).
  With nothing selected, the word under the caret is formatted.
- Line formats apply to **every line the selection touches** and toggle off
  when they are all that format already. Switching list type keeps nesting.
- Multi-line inline formatting is applied line by line, because emphasis
  cannot span a paragraph break.
- The markdown logic is `Editing/MarkdownFormatter.cs` (and `.Lists.cs`) -
  pure string functions, no WPF - so it can be tested without a window.

### To-do lists

Small things for working in checklists:

- **Click a checkbox in the preview** to tick it. The tick is made in the
  markdown (`[ ]` -> `[x]` on that line) as an ordinary edit - undoable, and
  the note shows as unsaved until `Ctrl+S`. It works with the editor hidden,
  so the preview-only view doubles as a checklist. The click is matched to its
  source line through Markdig's own parse, so a `- [ ]` inside a code block is
  never mistaken for a task.
- **Enter** at the end of a list item starts the next one: `- [ ] ` after a
  task, the next number after `3.`. Enter on an empty item ends the list.
  Inside a fenced code block Enter is just Enter.
- **Tab / Shift+Tab** on list items nests and un-nests them (sub-tasks). On a
  line that is not a list item, Tab still types a tab.
- **Alt+Up / Alt+Down** moves the current line (or selected lines) up or down -
  reordering a to-do list without cut and paste.
- The status bar shows **Tasks 3/7** for the open note, green when all done.

## Templates

**Templates** on the toolbar (or `Ctrl+Shift+N`, or File -> New from template)
opens the template list for the connected database, with each template's raw
markdown alongside.

- **Make one:** write it in the editor like any note, then **Save editor as
  template...** (in the dialog, or File -> Save as template). Any markdown at
  all. A name that is taken offers to replace it.
- **Use one:** **New note** (or double-click) starts a new note from it, in
  the selected folder; **Insert at cursor** drops it into the open note.
- **Placeholders** are filled in when a template is used, not when it is
  saved: `{{date}}` `{{time}}` `{{datetime}}` `{{weekday}}` `{{machine}}`, and
  `{{cursor}}` marks where the caret lands.
- Rename, delete (no soft delete - export first if in doubt), import, export.

Templates live in `Kat.NoteTemplates`, so each database has its own set; moving
them between databases is what export/import is for.

## Import and export (.md files)

Exported files are plain markdown with a short front matter block saying what
they are:

```markdown
---
devnotes: template
name: "Sprint to-do"
---

## {{date}}
- [ ] {{cursor}}
```

Notes carry `devnotes: note`, their `title`, `folder` path and last edit. That
is how an import tells templates from notes, so templates made in one database
can be exported and imported into another as templates. The content is written
byte-for-byte as stored (UTF-8, no BOM).

- **Export:** File -> Export note (the editor's text, unsaved edits included);
  right-click a folder -> Export notes as .md files (that folder and its
  subfolders, or "All notes", or "Unfiled" - into a new dated directory that
  mirrors the folder tree); Templates -> Export (selected, or all).
- **Import:** File -> Import markdown files, or Import a folder of markdown
  (recursive). Template files become templates (one question if names clash:
  replace / keep existing / cancel). Everything else becomes a **new** note -
  import never overwrites a note. A DevNotes note goes back into the folder it
  was exported from (created if missing); a plain .md file goes into the
  selected folder, plus its sub-directory when a folder was imported, and is
  titled by its first `# heading` or else its file name.
- Templates -> Import treats every chosen file as a template.

## Copy for Claude

**Copy for Claude** (toolbar, `Ctrl+Shift+C`) copies the open note - unsaved
edits included - ready to paste:

```text
<note title="Release checklist" folder="Work / Release" updated="2026-12-02 10:15" by="DESKTOP-1" tasks="3 of 7 done">
...the markdown, unchanged...
</note>
```

Right-click a folder -> **Copy notes for Claude** does the same for every note
under it, each in its own `<note>` inside one `<notes scope="..." count="...">`.

Why this shape, and not some other format: markdown is already the format
Claude reads best and most cheaply - converting to HTML, JSON or Word would
cost more tokens and lose nothing worth having. What does help, cheaply, is
(a) boundaries between documents when several are pasted at once and (b) the
context that lives outside the text - which note, which folder, how far along.
Wrapping each document in XML-style tags with its metadata is what
Anthropic's prompting guidance recommends for multiple documents. The wrapper
costs a few dozen tokens per note. For files left for Claude Code, the plain
.md export is already the right format.

## Two things the container test cannot tell you

1. **Permissions.** Container `sa` is sysadmin, so `CREATE SCHEMA` always
   succeeds. The bootstrap detects existing objects and skips the create
   batches rather than assuming DDL rights; if objects are missing and the login
   cannot create them, the app reports the real SQL error and offers
   retry / reconfigure / exit.
2. **Collation.** The container is `SQL_Latin1_General_CP1_CI_AS`. Tag names are
   lower-cased in application code regardless, so a case-sensitive client
   database behaves the same.

## sqlcmd gotchas found while testing

The filtered index `IX_DevNotes_EditedDate ... WHERE IsDeleted = 0` makes
`QUOTED_IDENTIFIER ON` mandatory for any DML against `Kat.DevNotes`.
`Microsoft.Data.SqlClient` sets that (so the app is fine), but plain `sqlcmd`
defaults it off and an `INSERT` fails with *"SET options have incorrect settings:
'QUOTED_IDENTIFIER'"* (error 1934). Use `-I` with sqlcmd, and `-C` to trust the
container's self-signed certificate:

```powershell
sqlcmd -S localhost,1433 -U sa -P '<container SA password>' -C -I -d DevNotes -Q "SELECT TOP 5 * FROM Kat.DevNotes"
```

## Deviations from the plan, and why

- Project creation used `dotnet new wpf -n DevNotes -f net8.0`; the installed
  SDK templates reject `-f net8.0-windows` (they accept `net8.0` and emit
  `net8.0-windows`). The resulting csproj matches what the plan requires.
- Added `Config/UserSettings.cs` and `Rendering/MarkdownRenderer.cs`'s embedded
  CSS loader: the plan's acceptance criterion "column widths persist across
  restart" needs somewhere to persist them, and the preview template needs the
  CSS inlined (section 7).
- Column widths are persisted as **proportions** and restored as star widths, not
  as pixel widths. Saving pixels turned the star-sized columns into fixed ones,
  so widening the window left an empty strip down the right-hand side. A
  settings file written by the first build held pixel widths; it is migrated to
  proportions once on load and then rewritten.
- Added the connection manager (`ConnectionProfile`, `ConnectionBook`,
  `ConnectionManagerDialog`) on request after Phase 1. `ConnectionStore` now
  holds one DPAPI-protected blob containing every profile, `ConnectionDialog` is
  the single-profile editor, and `App` owns activation so a failed switch can
  never leave the app half-connected. The legacy single-connection-string file is
  migrated into a profile named `Default`.
- Added syntax highlighting and the editor show/hide toggle on request after
  Phase 1. Neither is a plan item; both are additive and touch no data-layer
  behaviour.
- Added templates, .md import/export, the preview-pane toggle, the to-do list
  helpers and "Copy for Claude" on request. Templates need schema version 3.
- Added folders and the formatting toolbar on request. Folders are not a plan
  item (the plan has tags); they need schema version 2 - see *Folders* above.
  The toolbar is editor-only and touches no data-layer behaviour.
- WebView2's user data folder is pinned to `%LOCALAPPDATA%\DevNotes\WebView2`,
  because next to the executable it is not writable once installed under
  `Program Files`.
