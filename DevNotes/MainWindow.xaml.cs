using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevNotes.Config;
using DevNotes.Data;
using DevNotes.Rendering;
using Microsoft.Web.WebView2.Core;

namespace DevNotes;

/// <summary>
/// The shell: note list, source pane, live preview, status bar.
///
/// Two ordering details that matter - the preview render is debounced on a
/// ~300ms timer rather than run per keystroke, and nothing touches the WebView
/// until its asynchronous initialisation has completed.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan PreviewDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(5);

    private readonly string _machineName = Environment.MachineName;
    private readonly UserSettings _settings;
    private readonly DispatcherTimer _previewTimer;

    /// <summary>The note in the editor. <c>NoteId == 0</c> means "never saved".</summary>
    private Note _current = NewBlankNote();

    /// <summary>Tags round-tripped so an unrelated save never drops them.</summary>
    private IReadOnlyList<string> _currentTags = Array.Empty<string>();

    private bool _isDirty;
    private bool _suppressChangeTracking;   // set while the editor text is assigned programmatically
    private bool _isRefreshingList;         // set while ItemsSource / SelectedItem are being set
    private bool _isWebViewReady;
    private bool _isSyncingEditorPaneToggle;  // set while the menu/toolbar toggle state is assigned

    private const double EditorColumnMinWidth = 220;
    private const double SplitterWidth = 4;

    public MainWindow()
    {
        InitializeComponent();

        _settings = UserSettings.Load();
        ApplySettings();
        SetEditorPaneVisible(_settings.EditorPaneVisible);

        _previewTimer = new DispatcherTimer { Interval = PreviewDebounce };
        _previewTimer.Tick += PreviewTimer_Tick;

        Title = $"DevNotes - {_machineName}";

        LoadNoteList(selectNoteId: null);
        SelectFirstListedNote();
    }

    private NoteRepository Repository => ((App)Application.Current).Repository;

    private static Note NewBlankNote() => new()
    {
        NoteId = 0,
        Title = string.Empty,
        Content = string.Empty,
        RowVer = Array.Empty<byte>()
    };

    // ---------------------------------------------------------------------
    // Window lifecycle
    // ---------------------------------------------------------------------

    private void Window_Loaded(object sender, RoutedEventArgs e) => _ = InitialisePreviewAsync();

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!ConfirmDiscardOrSave())
        {
            e.Cancel = true;
            return;
        }

        CaptureSettings();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyboardDevice.Modifiers != ModifierKeys.Control) return;

        if (e.Key == Key.S)
        {
            e.Handled = true;
            SaveNote();
        }
        else if (e.Key == Key.N)
        {
            e.Handled = true;
            StartNewNote();
        }
        else if (e.Key == Key.E)
        {
            e.Handled = true;
            SetEditorPaneVisible(!_settings.EditorPaneVisible);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------------
    // Editor pane: show / hide
    // ---------------------------------------------------------------------

    private void ShowEditor_Click(object sender, RoutedEventArgs e) =>
        SetEditorPaneVisible(ShowEditorMenuItem.IsChecked);

    private void EditorPaneToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingEditorPaneToggle) return;

        SetEditorPaneVisible(true);
    }

    private void EditorPaneToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingEditorPaneToggle) return;

        SetEditorPaneVisible(false);
    }

    /// <summary>
    /// Shows or hides the title/markdown editor pane, leaving the note list and
    /// the rendered preview - the read-only "just show me the output" view.
    /// </summary>
    private void SetEditorPaneVisible(bool visible)
    {
        _settings.EditorPaneVisible = visible;
        ApplyEditorPaneVisibility();

        // Keep the menu item and the toolbar toggle in step. Assigning IsChecked
        // raises the toggle's events, so they are suppressed around it.
        _isSyncingEditorPaneToggle = true;
        try
        {
            ShowEditorMenuItem.IsChecked = visible;
            EditorPaneToggle.IsChecked = visible;
        }
        finally
        {
            _isSyncingEditorPaneToggle = false;
        }
    }

    private void ApplyEditorPaneVisibility()
    {
        var (listRatio, sourceRatio, previewRatio) = _settings.ColumnRatios();

        if (_settings.EditorPaneVisible)
        {
            SourcePane.Visibility = Visibility.Visible;

            ListColumn.Width = new GridLength(listRatio, GridUnitType.Star);
            SourceColumn.MinWidth = EditorColumnMinWidth;
            SourceColumn.Width = new GridLength(sourceRatio, GridUnitType.Star);
            PreviewColumn.Width = new GridLength(previewRatio, GridUnitType.Star);

            ListSplitterColumn.Width = new GridLength(SplitterWidth);
            SourceSplitterColumn.Width = new GridLength(SplitterWidth);
            ListSplitter.Visibility = Visibility.Visible;
            SourceSplitter.Visibility = Visibility.Visible;
            return;
        }

        // Hidden: collapse the editor and both splitters. The editor's share of
        // the width goes to the preview, because that is what the reader came
        // for; the note list keeps the size it had.
        ListColumn.Width = new GridLength(listRatio, GridUnitType.Star);
        SourceColumn.MinWidth = 0;                      // or the column cannot reach zero
        SourceColumn.Width = new GridLength(0);
        PreviewColumn.Width = new GridLength(sourceRatio + previewRatio, GridUnitType.Star);

        // Collapsed as well as zero-width: a zero-width TextBox would still be a
        // tab stop and would still be reachable by screen readers.
        SourcePane.Visibility = Visibility.Collapsed;

        ListSplitterColumn.Width = new GridLength(0);
        SourceSplitterColumn.Width = new GridLength(0);
        ListSplitter.Visibility = Visibility.Collapsed;   // it would resize the hidden editor
        SourceSplitter.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------------
    // Preview pane
    // ---------------------------------------------------------------------

    private async Task InitialisePreviewAsync()
    {
        try
        {
            // Keep WebView2's user data folder under %LOCALAPPDATA%: next to the
            // executable it is not writable once the app is installed under
            // Program Files, and that failure reads as a mysterious crash.
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DevNotes", "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);

            // CoreWebView2 is null until this completes - rendering before it
            // finishes is a null reference that reads as mysterious.
            await PreviewView.EnsureCoreWebView2Async(environment);

            PreviewView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            PreviewView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            PreviewView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            // Syntax highlighting. Injected rather than inlined into the HTML for
            // the reasons in MarkdownRenderer, and registered before the first
            // navigation so every render is highlighted as it loads.
            try
            {
                await PreviewView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    MarkdownRenderer.PreviewScript);
            }
            catch (Exception)
            {
                // Highlighting is decoration. Without it the preview is plain but
                // still correct, so it must never fail initialisation.
            }

            _isWebViewReady = true;
            await RenderPreviewAsync();
        }
        catch (Exception ex)
        {
            _isWebViewReady = false;
            PreviewView.Visibility = Visibility.Collapsed;
            PreviewFallback.Visibility = Visibility.Visible;
            PreviewFallback.Text =
                "The preview pane needs the Microsoft Edge WebView2 runtime, which is not available " +
                "on this machine. Notes can still be written and saved.\n\n" + ex.Message;
        }
    }

    private void SourceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressChangeTracking) return;

        MarkDirty();

        // Reset on every keystroke; the render happens when typing stops.
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressChangeTracking) return;

        MarkDirty();
    }

    private async void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        await RenderPreviewAsync();
    }

    /// <summary>Renders the current source, preserving the preview's scroll position.</summary>
    private async Task RenderPreviewAsync()
    {
        if (!_isWebViewReady) return;

        try
        {
            var scrollTop = await GetPreviewScrollTopAsync();
            var html = MarkdownRenderer.Render(SourceBox.Text);

            var navigated = new TaskCompletionSource();
            void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                PreviewView.NavigationCompleted -= OnNavigationCompleted;
                navigated.TrySetResult();
            }

            PreviewView.NavigationCompleted += OnNavigationCompleted;
            try
            {
                // NavigateToString resets the scroll position to the top, so it
                // is captured before and restored after.
                PreviewView.NavigateToString(html);
                await Task.WhenAny(navigated.Task, Task.Delay(NavigationTimeout));
            }
            finally
            {
                PreviewView.NavigationCompleted -= OnNavigationCompleted;
            }

            await SetPreviewScrollTopAsync(scrollTop);
        }
        catch (Exception)
        {
            // A failed render must never take the editor down; the next
            // keystroke will try again.
        }
    }

    private async Task<double> GetPreviewScrollTopAsync()
    {
        try
        {
            var json = await PreviewView.ExecuteScriptAsync(
                "(window.scrollY || document.documentElement.scrollTop || document.body.scrollTop || 0)");

            return double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private async Task SetPreviewScrollTopAsync(double scrollTop)
    {
        if (scrollTop <= 0) return;

        try
        {
            var invariant = scrollTop.ToString(CultureInfo.InvariantCulture);
            await PreviewView.ExecuteScriptAsync($"window.scrollTo(0, {invariant});");
        }
        catch (Exception)
        {
            // Scroll position is a nicety, never a reason to surface an error.
        }
    }

    // ---------------------------------------------------------------------
    // Note list and editor state
    // ---------------------------------------------------------------------

    private void LoadNoteList(int? selectNoteId)
    {
        IReadOnlyList<NoteSummary> items;
        try
        {
            // Search and tag filtering are Phase 2; the repository already takes
            // both, so wiring those controls later is a UI change only.
            items = Repository.List(null, null);
        }
        catch (Exception ex)
        {
            ShowError("Could not load the note list", ex);
            return;
        }

        _isRefreshingList = true;
        try
        {
            NoteList.ItemsSource = items;
            NoteList.SelectedItem = selectNoteId is null
                ? null
                : items.FirstOrDefault(i => i.NoteId == selectNoteId.Value);
        }
        finally
        {
            _isRefreshingList = false;
        }
    }

    private void SelectFirstListedNote()
    {
        var first = (NoteList.ItemsSource as IReadOnlyList<NoteSummary>)?.FirstOrDefault();
        if (first is null)
        {
            LoadIntoEditor(null);
            return;
        }

        _isRefreshingList = true;
        try
        {
            NoteList.SelectedItem = first;
        }
        finally
        {
            _isRefreshingList = false;
        }

        LoadNote(first.NoteId);
    }

    private void NoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshingList) return;

        var selectedId = (NoteList.SelectedItem as NoteSummary)?.NoteId;
        if (selectedId == _current.NoteId) return;   // re-selecting the open note is a no-op

        if (!ConfirmDiscardOrSave())
        {
            RestoreListSelection();
            return;
        }

        if (selectedId is null) LoadIntoEditor(null);
        else LoadNote(selectedId.Value);
    }

    private void RestoreListSelection()
    {
        var items = NoteList.ItemsSource as IReadOnlyList<NoteSummary>;

        _isRefreshingList = true;
        try
        {
            NoteList.SelectedItem = items?.FirstOrDefault(i => i.NoteId == _current.NoteId);
        }
        finally
        {
            _isRefreshingList = false;
        }
    }

    private void LoadNote(int noteId)
    {
        Note? note;
        try
        {
            note = Repository.Get(noteId);
        }
        catch (Exception ex)
        {
            ShowError("Could not open the note", ex);
            return;
        }

        if (note is null)
        {
            MessageBox.Show(this,
                "That note no longer exists - it may have been deleted on the other machine.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);

            LoadNoteList(selectNoteId: null);
            LoadIntoEditor(null);
            return;
        }

        LoadIntoEditor(note);
    }

    private void LoadIntoEditor(Note? note)
    {
        SetEditorText(note?.Title ?? string.Empty, note?.Content ?? string.Empty);

        _current = note ?? NewBlankNote();
        _currentTags = _current.Tags;
        _isDirty = false;

        UpdateStatusBar();
        _ = RenderPreviewAsync();
    }

    /// <summary>
    /// Assigns the editor text without raising the change tracking, and only
    /// when a value actually differs - otherwise the caret jumps to the start
    /// of the document on every save.
    /// </summary>
    private void SetEditorText(string title, string content)
    {
        _suppressChangeTracking = true;
        try
        {
            if (TitleBox.Text != title) TitleBox.Text = title;
            if (SourceBox.Text != content) SourceBox.Text = content;
        }
        finally
        {
            _suppressChangeTracking = false;
        }
    }

    // ---------------------------------------------------------------------
    // Save path and the staleness guard
    // ---------------------------------------------------------------------

    private void Save_Click(object sender, RoutedEventArgs e) => SaveNote();

    private bool SaveNote()
    {
        var title = (TitleBox.Text ?? string.Empty).Trim();
        if (title.Length == 0) title = "Untitled note";

        var content = SourceBox.Text ?? string.Empty;

        try
        {
            if (_current.NoteId == 0)
                return SaveAsNewNote(title, content);

            var result = Repository.Update(
                _current.NoteId, title, content, _machineName, _current.RowVer, _currentTags);

            switch (result)
            {
                case SaveResult.Saved:
                    AdoptServerState(_current.NoteId);
                    LoadNoteList(selectNoteId: _current.NoteId);
                    return true;

                case SaveResult.Conflict:
                    return ResolveConflict(title, content);

                default:
                    var answer = MessageBox.Show(this,
                        "This note has been deleted on the other machine, so your save was refused.\n\n" +
                        "Save your text as a new note instead?",
                        "DevNotes", MessageBoxButton.YesNo, MessageBoxImage.Warning);

                    return answer == MessageBoxResult.Yes && SaveAsNewNote(title, content);
            }
        }
        catch (Exception ex)
        {
            ShowError("Save failed - your text is still in the editor", ex);
            return false;
        }
    }

    private bool SaveAsNewNote(string title, string content)
    {
        var newNoteId = Repository.Create(title, content, _machineName, _currentTags);

        AdoptServerState(newNoteId);
        LoadNoteList(selectNoteId: newNoteId);
        return true;
    }

    /// <summary>
    /// Re-reads the row and adopts it as the new in-memory state. Besides
    /// refreshing the timestamps in the status bar, this is what keeps the
    /// in-memory <c>RowVer</c> current - without it the *next* save would
    /// falsely report a conflict.
    /// </summary>
    private void AdoptServerState(int noteId)
    {
        var fresh = Repository.Get(noteId);
        if (fresh is null)
        {
            LoadNoteList(selectNoteId: null);
            LoadIntoEditor(null);
            return;
        }

        _current = fresh;
        _currentTags = fresh.Tags;
        SetEditorText(fresh.Title, fresh.Content);
        _isDirty = false;

        UpdateStatusBar();
    }

    /// <summary>
    /// The row moved since it was loaded - someone saved from the other machine
    /// while this note sat open. There is no merge and deliberately no automatic
    /// retry: silently retrying is exactly the clobber this guard exists to
    /// prevent.
    /// </summary>
    private bool ResolveConflict(string title, string content)
    {
        var theirs = Repository.Get(_current.NoteId);
        if (theirs is null)
        {
            var deleted = MessageBox.Show(this,
                "The note was deleted on the other machine.\n\nSave your text as a new note instead?",
                "DevNotes", MessageBoxButton.YesNo, MessageBoxImage.Warning);

            return deleted == MessageBoxResult.Yes && SaveAsNewNote(title, content);
        }

        switch (ConflictDialog.Show(this, theirs.EditedOn, theirs.EditedDate))
        {
            case ConflictChoice.Reload:
                // Discard the local changes and take the server's version.
                _current = theirs;
                _currentTags = theirs.Tags;
                SetEditorText(theirs.Title, theirs.Content);
                _isDirty = false;
                UpdateStatusBar();
                LoadNoteList(selectNoteId: theirs.NoteId);
                return true;

            case ConflictChoice.Overwrite:
                // Compare-and-swap again on the freshly read RowVer. If the row
                // moves once more this reports a conflict again rather than
                // clobbering - which is the entire point of the guard.
                _current.RowVer = theirs.RowVer;

                var overwritten = Repository.Update(
                    _current.NoteId, title, content, _machineName, _current.RowVer, _currentTags);

                if (overwritten == SaveResult.Saved)
                {
                    AdoptServerState(_current.NoteId);
                    LoadNoteList(selectNoteId: _current.NoteId);
                    return true;
                }

                MessageBox.Show(this,
                    "The note changed again before the overwrite could be applied, so nothing was written. " +
                    "Your text is still in the editor - try saving again.",
                    "DevNotes", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;

            case ConflictChoice.SaveAsNew:
                return SaveAsNewNote(title, content);

            default:
                return false;   // Cancel - leave the editor exactly as it is
        }
    }

    // ---------------------------------------------------------------------
    // Commands
    // ---------------------------------------------------------------------

    private void NewNote_Click(object sender, RoutedEventArgs e) => StartNewNote();

    private void StartNewNote()
    {
        if (!ConfirmDiscardOrSave()) return;

        _isRefreshingList = true;
        try
        {
            NoteList.SelectedIndex = -1;
        }
        finally
        {
            _isRefreshingList = false;
        }

        LoadIntoEditor(null);
    }

    private void Connections_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardOrSave()) return;

        var app = (App)Application.Current;

        // False means either nothing changed, or the switch failed - in which
        // case the previous connection is still in force and App has already
        // reported why.
        if (!app.ManageConnections(this)) return;

        // Everything on screen came from the previous database.
        LoadNoteList(selectNoteId: null);
        SelectFirstListedNote();
    }

    /// <summary>
    /// Gives the user the chance to save before anything discards the editor's
    /// contents. Returns false only when they cancel.
    /// </summary>
    private bool ConfirmDiscardOrSave()
    {
        if (!_isDirty) return true;

        var answer = MessageBox.Show(this,
            "This note has unsaved changes.\n\nYes: save them first.\nNo: discard them.\nCancel: stay here.",
            "DevNotes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        return answer switch
        {
            MessageBoxResult.Yes => SaveNote(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    // ---------------------------------------------------------------------
    // Dirty tracking and status bar
    // ---------------------------------------------------------------------

    private void MarkDirty()
    {
        if (_isDirty) return;

        _isDirty = true;
        UpdateStatusBar();
    }

    private void UpdateStatusBar()
    {
        // Attribution is by machine, not user. Timestamps are stored UTC and
        // shown in local time.
        StatusLeft.Text = _current.NoteId == 0
            ? $"Machine: {_machineName}   |   New note, not saved yet"
            : $"Machine: {_machineName}" +
              $"   |   Created {Timestamps.Format(_current.CreatedDate)} on {_current.CreatedOn}" +
              $"   |   Last edited {Timestamps.Format(_current.EditedDate)} on {_current.EditedOn}";

        // Which database these notes are coming from - two machines, and more
        // than one target once the connection manager is in play.
        StatusConnection.Text = ((App)Application.Current).ActiveProfile?.Describe() ?? string.Empty;

        StatusRight.Text = _isDirty ? "Unsaved changes" : "Saved";
        StatusRight.Foreground = (Brush)FindResource(_isDirty ? "AccentBrush" : "SubtleTextBrush");
    }

    private void ShowError(string what, Exception ex)
    {
        MessageBox.Show(this, $"{what}.\n\n{ex.Message}", "DevNotes",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------------------------------------------------------------------
    // Window geometry and column widths
    // ---------------------------------------------------------------------

    private void ApplySettings()
    {
        if (_settings.WindowWidth >= MinWidth) Width = _settings.WindowWidth;
        if (_settings.WindowHeight >= MinHeight) Height = _settings.WindowHeight;

        if (_settings.WindowLeft is { } left
            && _settings.WindowTop is { } top
            && IsOnScreen(new Rect(left, top, Width, Height)))
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        if (_settings.WindowMaximized)
            WindowState = System.Windows.WindowState.Maximized;

        // Window geometry only - the column widths are owned by
        // ApplyEditorPaneVisibility, which also handles the editor being hidden.
    }

    private void CaptureSettings()
    {
        // While maximised, RestoreBounds holds the geometry worth persisting.
        var bounds = WindowState == System.Windows.WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (bounds.Width > 0 && bounds.Height > 0)
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }

        _settings.WindowMaximized = WindowState == System.Windows.WindowState.Maximized;

        // Store proportions rather than pixels; the columns are star-sized, so
        // these are what the layout actually needs to be restored to.
        //
        // Only while the editor pane is visible: hidden, the source column is
        // zero-width, and storing that would lose the split the user had chosen
        // once they show the editor again.
        if (_settings.EditorPaneVisible)
        {
            var paneWidth = ListColumn.ActualWidth + SourceColumn.ActualWidth + PreviewColumn.ActualWidth;
            if (paneWidth > 0)
            {
                _settings.ListColumnRatio = ListColumn.ActualWidth / paneWidth;
                _settings.SourceColumnRatio = SourceColumn.ActualWidth / paneWidth;
                _settings.PreviewColumnRatio = PreviewColumn.ActualWidth / paneWidth;
            }
        }

        _settings.Save();
    }

    /// <summary>Stops a restored position from putting the window on a monitor that is gone.</summary>
    private static bool IsOnScreen(Rect windowBounds)
    {
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        return virtualScreen.Contains(new Point(windowBounds.Left, windowBounds.Top));
    }
}