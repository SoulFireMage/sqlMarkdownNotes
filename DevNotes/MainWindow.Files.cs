using System.IO;
using System.Text;
using System.Windows;
using DevNotes.Diagnostics;
using DevNotes.Transfer;
using Microsoft.Win32;

namespace DevNotes;

/// <summary>
/// DevNotes as a plain markdown editor: opening a .md file (from the command
/// line - a double-click - or File -> Open), saving back to it, and running
/// with no database at all.
///
/// A file opens as a new, unsaved note titled after the file name. Nothing is
/// written to the database unless Save is pressed, at which point it becomes
/// an ordinary note and the link to the file is dropped. Until then, saving
/// goes back to the file (Ctrl+Shift+S, or Ctrl+S with no database).
/// </summary>
public partial class MainWindow
{
    private const long MaxOpenBytes = 20 * 1024 * 1024;

    /// <summary>The file the editor's text came from (and saves back to); null for a database note.</summary>
    private string? _currentFile;

    /// <summary>The file's own encoding, so saving does not add or strip a byte-order mark.</summary>
    private Encoding _currentFileEncoding = MarkdownFile.FileEncoding;

    private string _connectedToolbarHint = string.Empty;

    private bool IsConnected => ((App)Application.Current).IsConnected;

    /// <summary>A note that lives only in a file: opened from one and not yet saved to the database.</summary>
    private bool IsFileDocument => _currentFile is not null && _current.NoteId == 0;

    // ---------------------------------------------------------------------
    // Connected / standalone
    // ---------------------------------------------------------------------

    /// <summary>
    /// Enables what needs the database only while there is one. Without it
    /// the editor, preview, formatting, export and Copy for Claude all still
    /// work; File -> Connections connects.
    /// </summary>
    private void ApplyConnectionState()
    {
        if (_connectedToolbarHint.Length == 0) _connectedToolbarHint = ToolbarNote.Text;

        var connected = IsConnected;
        UIElement[] databaseOnly =
        {
            SaveMenuItem, NewFolderMenuItem, NewFromTemplateMenuItem, SaveAsTemplateMenuItem,
            ManageTemplatesMenuItem, ImportFilesMenuItem, ImportDirectoryMenuItem,
            RefreshMenuItem, FindMenuItem, SaveButton, RefreshButton, TemplatesButton, ListPane
        };
        foreach (var element in databaseOnly) element.IsEnabled = connected;

        ToolbarNote.Text = connected
            ? _connectedToolbarHint
            : "Not connected - Ctrl+S saves to a file · Ctrl+O open · File → Connections to connect";

        UpdateWindowTitle();
        UpdateStatusBar();
    }

    private void UpdateWindowTitle()
    {
        var title = _currentFile is not null && _current.NoteId == 0
            ? $"{Path.GetFileName(_currentFile)} - DevNotes"
            : $"DevNotes - {_machineName}";

        Title = IsConnected ? title : title + " (not connected)";
        UpdateFileSaveButton();
    }

    /// <summary>
    /// The toolbar's right-hand "Save: name.md" button and the folder beside it.
    /// Visible only while the document is a file rather than a database note, so
    /// it follows links to other files and disappears once the text is saved to
    /// the database. Called whenever the title or the dirty state changes.
    /// </summary>
    private void UpdateFileSaveButton()
    {
        if (FileSavePanel is null) return; // during InitializeComponent

        if (!IsFileDocument)
        {
            FileSavePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var path = _currentFile!;
        var name = Path.GetFileName(path);
        var folder = Path.GetDirectoryName(path) ?? string.Empty;

        FileSaveButton.Content = _isDirty ? $"Save: {name} •" : $"Save: {name}";
        FileSaveButton.ToolTip = _isDirty
            ? $"Save your changes back to {path}"
            : $"{path} - no unsaved changes";

        // Long folders keep their end - the part that tells files apart.
        const int maxFolder = 60;
        FilePathText.Text = folder.Length <= maxFolder ? folder : "…" + folder[^(maxFolder - 1)..];
        FilePathText.ToolTip = path;

        FileSavePanel.Visibility = Visibility.Visible;
    }

    // ---------------------------------------------------------------------
    // Open
    // ---------------------------------------------------------------------

    private void OpenFile_Click(object sender, RoutedEventArgs e) => PromptOpenFile();

    private void PromptOpenFile()
    {
        if (!ConfirmDiscardOrSave()) return;

        var picker = new OpenFileDialog
        {
            Title = "Open a markdown file",
            Filter = "Markdown (*.md;*.markdown;*.txt)|*.md;*.markdown;*.txt|All files (*.*)|*.*"
        };
        if (_currentFile is not null) picker.InitialDirectory = Path.GetDirectoryName(_currentFile);
        if (picker.ShowDialog(this) != true) return;

        if (OpenFile(picker.FileName)) ClearLinkHistory();
    }

    /// <summary>
    /// Loads a file into the editor as a new, unsaved note titled after the
    /// file. The text is taken exactly as it is - front matter and all - since
    /// it may be saved straight back. Does not ask about unsaved changes;
    /// callers do that first.
    /// </summary>
    private bool OpenFile(string path)
    {
        string text;
        Encoding encoding;
        try
        {
            if (new FileInfo(path).Length > MaxOpenBytes)
            {
                MessageBox.Show(this, $"{Path.GetFileName(path)} is larger than 20 MB - too big to open as a note.",
                    "DevNotes", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var bytes = File.ReadAllBytes(path);
            encoding = DetectEncoding(bytes);
            using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            ShowError($"Could not open {Path.GetFileName(path)}", ex);
            return false;
        }

        _isRefreshingList = true;
        try
        {
            NoteList.SelectedIndex = -1;
        }
        finally
        {
            _isRefreshingList = false;
        }

        // A new note, filed (if it is ever saved to the database) wherever a
        // new note would go.
        _current = NewBlankNote(FolderForNewNote());
        _currentTags = _current.Tags;
        SetEditorText(Path.GetFileNameWithoutExtension(path), text);
        _currentFile = path;
        _currentFileEncoding = encoding;
        _isDirty = false;

        SourceBox.Select(0, 0);
        UpdateWindowTitle();
        UpdateStatusBar();
        _ = RenderPreviewAsync(preserveScroll: false);

        Log.Info($"Opened file {path}");
        return true;
    }

    /// <summary>
    /// UTF-8 unless the file starts with a byte-order mark saying otherwise.
    /// Remembered so a file that had a BOM keeps it, and one without stays without.
    /// </summary>
    private static Encoding DetectEncoding(byte[] bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        if (bytes is [0xFF, 0xFE, ..]) return new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        if (bytes is [0xFE, 0xFF, ..]) return new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        return MarkdownFile.FileEncoding;
    }

    // ---------------------------------------------------------------------
    // Save to a file
    // ---------------------------------------------------------------------

    private void SaveFile_Click(object sender, RoutedEventArgs e) => SaveToFile(saveAs: false);

    private void SaveFileAs_Click(object sender, RoutedEventArgs e) => SaveToFile(saveAs: true);

    /// <summary>
    /// Ctrl+S: the database when connected (a file note then becomes an
    /// ordinary note), otherwise the file.
    /// </summary>
    private bool SaveDocument() => IsConnected ? SaveNote() : SaveToFile(saveAs: false);

    /// <summary>
    /// Writes the editor's markdown, exactly as it is, to a file. A note that
    /// is not in the database becomes linked to that file; a database note
    /// stays a database note and this is just a copy of its text.
    /// </summary>
    private bool SaveToFile(bool saveAs)
    {
        var path = IsFileDocument ? _currentFile : null;

        if (path is null || saveAs)
        {
            var (title, _) = ReadEditor();
            var picker = new SaveFileDialog
            {
                Title = "Save markdown to a file",
                FileName = path is null ? MarkdownFile.SafeFileName(title) + ".md" : Path.GetFileName(path),
                Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt|All files (*.*)|*.*",
                DefaultExt = ".md"
            };
            if (path is not null) picker.InitialDirectory = Path.GetDirectoryName(path);
            if (picker.ShowDialog(this) != true) return false;

            path = picker.FileName;
        }

        var encoding = IsFileDocument ? _currentFileEncoding : MarkdownFile.FileEncoding;
        try
        {
            File.WriteAllText(path, SourceBox.Text ?? string.Empty, encoding);
        }
        catch (Exception ex)
        {
            ShowError($"Could not save {Path.GetFileName(path)} - your text is still in the editor", ex);
            return false;
        }

        Log.Info($"Saved to file {path}");

        if (_current.NoteId == 0)
        {
            _currentFile = path;
            _currentFileEncoding = encoding;
            _isDirty = false;
            UpdateWindowTitle();
            UpdateStatusBar();
        }

        Flash($"Saved to {path}");
        return true;
    }
}
