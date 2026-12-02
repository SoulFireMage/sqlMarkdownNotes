using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using DevNotes.Data;
using DevNotes.Editing;
using DevNotes.Folders;
using DevNotes.Rendering;
using DevNotes.Templates;
using DevNotes.Transfer;
using Microsoft.Win32;

namespace DevNotes;

/// <summary>
/// Templates, .md import/export, and "Copy for Claude". The file format and the
/// database work live in <see cref="MarkdownTransfer"/> and
/// <see cref="MarkdownFile"/>; this file picks files, asks questions and
/// reloads the list.
/// </summary>
public partial class MainWindow
{
    // ---------------------------------------------------------------------
    // Templates
    // ---------------------------------------------------------------------

    private void Templates_Click(object sender, RoutedEventArgs e) => OpenTemplates();

    private void OpenTemplates()
    {
        var dialog = new TemplatesDialog(Repository, _machineName, TitleBox.Text, SourceBox.Text,
            canInsert: _settings.EditorPaneVisible)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true || dialog.ChosenTemplate is not { } template) return;

        var (text, caret) = TemplateText.Expand(template.Content, DateTime.Now, _machineName);

        if (dialog.Action == TemplateAction.NewNote)
        {
            if (!StartNewNote()) return;   // the unsaved-changes prompt was cancelled

            // An ordinary edit, so the new note is "unsaved" and the preview renders.
            SourceBox.Text = text;
            SetEditorPaneVisible(true);
            TitleBox.Focus();
            SourceBox.Select(caret, 0);
            return;
        }

        if (dialog.Action == TemplateAction.InsertAtCursor)
        {
            var at = SourceBox.SelectionStart;
            ApplyFormat((t, s, l) => MarkdownFormatter.InsertText(t, s, l, text));
            SourceBox.Select(at + caret, 0);
        }
    }

    private void SaveAsTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (SourceBox.Text.Trim().Length == 0)
        {
            MessageBox.Show(this, "The editor is empty - write the template first, then save it as a template.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var name = TemplatesDialog.SaveAsTemplate(this, Repository, _machineName, TitleBox.Text, SourceBox.Text);
        if (name is not null) Flash($"Saved as template \"{name}\".");
    }

    // ---------------------------------------------------------------------
    // Export
    // ---------------------------------------------------------------------

    /// <summary>The note in the editor - unsaved edits included - as one .md file.</summary>
    private void ExportNote_Click(object sender, RoutedEventArgs e)
    {
        var (title, content) = ReadEditor();

        var picker = new SaveFileDialog
        {
            Title = "Export note",
            FileName = MarkdownFile.SafeFileName(title) + ".md",
            Filter = "Markdown (*.md)|*.md",
            DefaultExt = ".md"
        };
        if (picker.ShowDialog(this) != true) return;

        try
        {
            var edited = _current.NoteId == 0 ? (DateTime?)null : _current.EditedDate;
            var text = MarkdownFile.ForNote(title, FolderPath(_current.FolderId), edited,
                _current.NoteId == 0 ? null : _current.EditedOn, content);
            File.WriteAllText(picker.FileName, text, MarkdownFile.FileEncoding);
            Flash($"Exported to {picker.FileName}");
        }
        catch (Exception ex)
        {
            ShowError("Export failed", ex);
        }
    }

    /// <summary>
    /// Every note in the selected folder and its subfolders (or all, or the
    /// unfiled ones), as .md files in a new directory that mirrors the tree.
    /// Ignores the search box: an export is of the folder, not of the matches.
    /// </summary>
    private void ExportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFolderNode() is not { } node) return;

        var picker = new OpenFolderDialog { Title = $"Export \"{node.Path}\" to..." };
        if (picker.ShowDialog(this) != true) return;

        try
        {
            var notes = NotesUnder(node);
            if (notes.Count == 0)
            {
                MessageBox.Show(this, $"\"{node.Path}\" has no notes to export.", "DevNotes",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var directory = MarkdownTransfer.NewExportDirectory(picker.FolderName, node.Name);
            var count = Busy(() => MarkdownTransfer.ExportNotes(Repository, notes.Select(n => n.NoteId), _folderById, node, directory));

            MessageBox.Show(this, $"Exported {count} note(s) to:\n{directory}", "DevNotes",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowError("Export failed", ex);
        }
    }

    /// <summary>All notes listed under a tree node, from a fresh, unsearched read.</summary>
    private IReadOnlyList<NoteSummary> NotesUnder(FolderNode node)
    {
        var all = Repository.List(null, null);
        return node.Kind == FolderNodeKind.All ? all : all.Where(n => node.Lists(n, _folderById)).ToList();
    }

    // ---------------------------------------------------------------------
    // Import
    // ---------------------------------------------------------------------

    private void ImportFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Import markdown files",
            Filter = "Markdown (*.md;*.markdown;*.txt)|*.md;*.markdown;*.txt|All files (*.*)|*.*",
            Multiselect = true
        };
        if (picker.ShowDialog(this) != true) return;

        ImportMarkdown(picker.FileNames.Select(f => new ImportFile(f, Array.Empty<string>())).ToList());
    }

    private void ImportDirectory_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Import every .md file in a folder (and its subfolders)" };
        if (picker.ShowDialog(this) != true) return;

        try
        {
            ImportMarkdown(MarkdownTransfer.FilesUnder(picker.FolderName));
        }
        catch (Exception ex)
        {
            ShowError("Import failed", ex);
        }
    }

    /// <summary>
    /// Files exported as templates become templates; everything else becomes a
    /// new note, filed by its front matter, else by its sub-directory, under the
    /// selected folder. Nothing in the editor is touched.
    /// </summary>
    private void ImportMarkdown(IReadOnlyList<ImportFile> files)
    {
        if (files.Count == 0)
        {
            MessageBox.Show(this, "No .md files were found.", "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var summary = new ImportSummary();
        var items = MarkdownTransfer.Read(files, summary.Failures);

        var notes = items.Count(i => !i.IsTemplate(false));
        var templates = items.Count - notes;
        var target = SelectedFolderNode() is { Kind: FolderNodeKind.Folder } folder ? folder : null;

        var plan = $"Import {files.Count} file(s)?\n\n" +
                   $"  • {notes} as new note(s)" +
                   (notes > 0 ? $", into {(target is null ? "Unfiled" : $"\"{target.Path}\"")} unless the file says which folder it came from" : string.Empty) +
                   $"\n  • {templates} as template(s) (files exported as templates)";
        if (MessageBox.Show(this, plan, "DevNotes", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        try
        {
            var replace = TemplatesDialog.AskReplaceTemplates(this, Repository,
                items.Where(i => i.IsTemplate(false)).Select(i => i.Parsed.Name));
            if (replace is null) return;

            var path = target is null ? Array.Empty<string>() : target.Path.Split(MarkdownFile.FolderSeparator);
            Busy(() => MarkdownTransfer.Import(Repository, _machineName, items, allAsTemplates: false, path, replace.Value, summary));
        }
        catch (Exception ex)
        {
            ShowError("Import failed", ex);
        }

        ReloadAfterFolderChange();
        MessageBox.Show(this, summary.Describe(), "DevNotes", MessageBoxButton.OK,
            summary.Failures.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------------
    // Copy for Claude
    // ---------------------------------------------------------------------

    private void CopyForClaude_Click(object sender, RoutedEventArgs e) => CopyNoteForClaude();

    /// <summary>The open note - as it is in the editor, unsaved edits included - with its context.</summary>
    private void CopyNoteForClaude()
    {
        var (title, content) = ReadEditor();
        var (done, total) = MarkdownRenderer.CountTasks(content);
        var saved = _current.NoteId != 0;

        var text = ClaudeFormat.Note(new ClaudeFormat.NoteInfo(
            title, FolderPath(_current.FolderId),
            saved ? _current.EditedDate : null, saved ? _current.EditedOn : null,
            done, total, content));

        if (TrySetClipboard(text))
            Flash($"Copied \"{title}\" for Claude - {text.Length:N0} characters. Paste it into Claude.");
    }

    private void CopyFolderForClaude_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFolderNode() is not { } node) return;

        try
        {
            var notes = Busy(() => NotesUnder(node)
                .Select(n => Repository.Get(n.NoteId))
                .OfType<Note>()
                .Select(n =>
                {
                    var (done, total) = MarkdownRenderer.CountTasks(n.Content);
                    return new ClaudeFormat.NoteInfo(n.Title, FolderPath(n.FolderId), n.EditedDate, n.EditedOn, done, total, n.Content);
                })
                .ToList());

            if (notes.Count == 0)
            {
                Flash($"\"{node.Path}\" has no notes to copy.");
                return;
            }

            var text = ClaudeFormat.Notes(node.Path, notes);
            if (TrySetClipboard(text))
                Flash($"Copied {notes.Count} note(s) from \"{node.Path}\" for Claude - {text.Length:N0} characters.");
        }
        catch (Exception ex)
        {
            ShowError("Could not copy the folder", ex);
        }
    }

    /// <summary>The clipboard can be held open by another app for a moment; retry briefly before giving up.</summary>
    private bool TrySetClipboard(string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (COMException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                ShowError("Could not copy to the clipboard", ex);
                return false;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Small helpers
    // ---------------------------------------------------------------------

    /// <summary>A one-off message in the status bar; the next status update replaces it.</summary>
    private void Flash(string message) => StatusLeft.Text = message;

    /// <summary>Wait cursor around something that reads many notes over the VPN.</summary>
    private T Busy<T>(Func<T> work)
    {
        var previous = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            return work();
        }
        finally
        {
            Mouse.OverrideCursor = previous;
        }
    }
}
