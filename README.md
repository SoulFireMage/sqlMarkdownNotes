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

## Search and refresh

- **Search** (`Ctrl+F`, or **View -> Find notes**) sits at the top of the note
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
- WebView2's user data folder is pinned to `%LOCALAPPDATA%\DevNotes\WebView2`,
  because next to the executable it is not writable once installed under
  `Program Files`.
