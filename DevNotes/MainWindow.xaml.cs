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
using DevNotes.Diagnostics;
using DevNotes.Folders;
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
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(5);

    private readonly string _machineName = Environment.MachineName;
    private readonly UserSettings _settings;
    private readonly DispatcherTimer _previewTimer;
    private readonly DispatcherTimer _searchTimer;

    /// <summary>
    /// The search the note list is filtered by - what was last applied, not
    /// what is half-typed in the box. Every list reload (save, refresh,
    /// connection switch) honours it.
    /// </summary>
    private string _appliedSearch = string.Empty;

    /// <summary>Local time the note list was last read from the server, for the status bar.</summary>
    private DateTime? _listLoadedAt;

    /// <summary>The note in the editor. <c>NoteId == 0</c> means "never saved".</summary>
    private Note _current = NewBlankNote();

    /// <summary>Tags round-tripped so an unrelated save never drops them.</summary>
    private IReadOnlyList<string> _currentTags = Array.Empty<string>();

    private bool _isDirty;
    private bool _suppressChangeTracking;   // set while the editor text is assigned programmatically
    private bool _isRefreshingList;         // set while ItemsSource / SelectedItem are being set
    private bool _isWebViewReady;
    private bool _previewIsStale;            // a render was skipped while the preview was hidden
    private bool _isSyncingEditorPaneToggle;  // set while the menu/toolbar toggle state is assigned

    private const double EditorColumnMinWidth = 220;
    private const double SplitterWidth = 4;

    public MainWindow()
    {
        InitializeComponent();

        _settings = UserSettings.Load();
        ApplySettings();
        ApplyPaneVisibility();
        InitialiseFolderPane();
        InitialiseFormatBar();

        _previewTimer = new DispatcherTimer { Interval = PreviewDebounce };
        _previewTimer.Tick += PreviewTimer_Tick;

        _searchTimer = new DispatcherTimer { Interval = SearchDebounce };
        _searchTimer.Tick += SearchTimer_Tick;

        LoadNoteList(selectNoteId: null);

        // Started by double-clicking a file: open it, unsaved. Otherwise the
        // first note, as before (or a blank page with no database).
        var startupFile = ((App)Application.Current).StartupFile;
        if (startupFile is null || !OpenFile(startupFile))
            SelectFirstListedNote();

        ApplyConnectionState();
    }

    /// <summary>
    /// The database. Everything that uses it is disabled while not connected
    /// (see <see cref="ApplyConnectionState"/>), so reaching this offline is a bug.
    /// </summary>
    private NoteRepository Repository =>
        ((App)Application.Current).Repository
        ?? throw new InvalidOperationException("DevNotes is not connected to a database.");

    /// <param name="folderId">Where the note will be filed when it is first saved.</param>
    private static Note NewBlankNote(int? folderId = null) => new()
    {
        NoteId = 0,
        Title = string.Empty,
        Content = string.Empty,
        RowVer = Array.Empty<byte>(),
        FolderId = folderId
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
        // Back along followed links. Alt+key arrives as Key.System.
        if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && e.Key == Key.System)
        {
            if (e.SystemKey == Key.Left && _linkHistory.Count > 0)
            {
                e.Handled = true;
                GoBack();
                return;
            }
            if (e.SystemKey == Key.Right && _forwardHistory.Count > 0)
            {
                e.Handled = true;
                GoForward();
                return;
            }
        }

        // F3 / Shift+F3: next / previous match in this note.
        if (e.Key == Key.F3 && (e.KeyboardDevice.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
        {
            e.Handled = true;
            FindStep(e.KeyboardDevice.Modifiers == ModifierKeys.Shift ? -1 : +1);
            return;
        }

        // Esc closes the find bar from anywhere but the note search box,
        // which has its own Esc (clear the search).
        if (e.Key == Key.Escape && e.KeyboardDevice.Modifiers == ModifierKeys.None
            && IsFindOpen && !SearchBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            CloseFindBar();
            return;
        }

        if (e.Key == Key.F5 && e.KeyboardDevice.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (IsConnected) RefreshFromServer();
            return;
        }

        if (e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.N)
            {
                e.Handled = true;
                if (IsConnected) OpenTemplates();
            }
            else if (e.Key == Key.S)
            {
                e.Handled = true;
                SaveToFile(saveAs: false);
            }
            else if (e.Key == Key.C)
            {
                e.Handled = true;
                CopyNoteForClaude();
            }
            else if (e.Key == Key.F)
            {
                // Search the note list (Ctrl+F is find in this note).
                e.Handled = true;
                if (IsConnected) FocusSearch();
            }
            return;
        }

        if (e.KeyboardDevice.Modifiers != ModifierKeys.Control) return;

        if (SourceBox.IsKeyboardFocused && HandleFormatShortcut(e.Key))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F)
        {
            e.Handled = true;
            OpenFindBar();
        }
        else if (e.Key == Key.S)
        {
            e.Handled = true;
            SaveDocument();
        }
        else if (e.Key == Key.O)
        {
            e.Handled = true;
            PromptOpenFile();
        }
        else if (e.Key == Key.N)
        {
            e.Handled = true;
            _ = StartNewNote();
        }
        else if (e.Key == Key.E)
        {
            e.Handled = true;
            SetEditorPaneVisible(!_settings.EditorPaneVisible);
        }
        else if (e.Key == Key.P)
        {
            e.Handled = true;
            SetPreviewPaneVisible(!_settings.PreviewPaneVisible);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------------
    // Editor and preview panes: show / hide
    // ---------------------------------------------------------------------

    private void ShowEditor_Click(object sender, RoutedEventArgs e) =>
        SetEditorPaneVisible(ShowEditorMenuItem.IsChecked);

    private void ShowPreview_Click(object sender, RoutedEventArgs e) =>
        SetPreviewPaneVisible(ShowPreviewMenuItem.IsChecked);

    private void EditorPaneToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isSyncingEditorPaneToggle) SetEditorPaneVisible(true);
    }

    private void EditorPaneToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (!_isSyncingEditorPaneToggle) SetEditorPaneVisible(false);
    }

    private void PreviewPaneToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isSyncingEditorPaneToggle) SetPreviewPaneVisible(true);
    }

    private void PreviewPaneToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (!_isSyncingEditorPaneToggle) SetPreviewPaneVisible(false);
    }

    /// <summary>
    /// Shows or hides the title/markdown editor pane, leaving the note list and
    /// the rendered preview - the read-only "just show me the output" view.
    /// Hiding it while the preview is hidden brings the preview back: one of
    /// the two is always on screen.
    /// </summary>
    private void SetEditorPaneVisible(bool visible)
    {
        _settings.EditorPaneVisible = visible;
        if (!visible) _settings.PreviewPaneVisible = true;
        ApplyPaneVisibility();
    }

    /// <summary>
    /// Shows or hides the rendered preview, leaving the raw markdown - for when
    /// it is the source you need to read. Same one-always-visible rule.
    /// </summary>
    private void SetPreviewPaneVisible(bool visible)
    {
        _settings.PreviewPaneVisible = visible;
        if (!visible) _settings.EditorPaneVisible = true;
        ApplyPaneVisibility();
    }

    private void ApplyPaneVisibility()
    {
        var editor = _settings.EditorPaneVisible;
        var preview = _settings.PreviewPaneVisible || !editor;
        var (listRatio, sourceRatio, previewRatio) = _settings.ColumnRatios();

        // A hidden pane's share of the width goes to the pane that is left; the
        // note list keeps the size it had. Collapsed as well as zero-width: a
        // zero-width TextBox would still be a tab stop and reachable by screen
        // readers, and a hidden WebView2 window must not paint.
        ListColumn.Width = new GridLength(listRatio, GridUnitType.Star);

        SourcePane.Visibility = editor ? Visibility.Visible : Visibility.Collapsed;
        SourceColumn.MinWidth = editor ? EditorColumnMinWidth : 0;   // or the column cannot reach zero
        SourceColumn.Width = editor
            ? new GridLength(preview ? sourceRatio : sourceRatio + previewRatio, GridUnitType.Star)
            : new GridLength(0);

        PreviewPane.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        PreviewColumn.MinWidth = preview ? EditorColumnMinWidth : 0;
        PreviewColumn.Width = preview
            ? new GridLength(editor ? previewRatio : sourceRatio + previewRatio, GridUnitType.Star)
            : new GridLength(0);

        // The list splitter resizes list against editor, so it goes with the
        // editor; the middle splitter only makes sense with both panes up.
        ListSplitterColumn.Width = new GridLength(editor ? SplitterWidth : 0);
        ListSplitter.Visibility = editor ? Visibility.Visible : Visibility.Collapsed;
        SourceSplitterColumn.Width = new GridLength(editor && preview ? SplitterWidth : 0);
        SourceSplitter.Visibility = editor && preview ? Visibility.Visible : Visibility.Collapsed;

        // Keep the menu items and toolbar toggles in step. Assigning IsChecked
        // raises the toggles' events, so they are suppressed around it.
        _isSyncingEditorPaneToggle = true;
        try
        {
            ShowEditorMenuItem.IsChecked = editor;
            EditorPaneToggle.IsChecked = editor;
            ShowPreviewMenuItem.IsChecked = preview;
            PreviewPaneToggle.IsChecked = preview;
        }
        finally
        {
            _isSyncingEditorPaneToggle = false;
        }

        // Renders are skipped while the preview is hidden; catch up on showing it.
        if (preview && _previewIsStale) _ = RenderPreviewAsync();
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

            // A trimmed right-click menu: Copy, Select all, Find (see Find.cs).
            PreviewView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            PreviewView.CoreWebView2.ContextMenuRequested += PreviewView_ContextMenuRequested;
            PreviewView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            PreviewView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            // Switch off the browser's own shortcuts: its F5 reloads a
            // NavigateToString page (a blank preview) and its Ctrl+F opens its
            // own find bar; DevNotes' find bar searches editor and preview together.
            // AcceleratorKeyPressed still fires regardless of this setting, and
            // the WPF control forwards it as window key events, which is how
            // Window_PreviewKeyDown gets F5 / Ctrl+F with the preview focused.
            // Also drops browser zoom and print; copy and select-all still work.
            PreviewView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

            // Syntax highlighting. Injected rather than inlined into the HTML for
            // the reasons in MarkdownRenderer, and registered before the first
            // navigation so every render is highlighted as it loads.
            try
            {
                await PreviewView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    MarkdownRenderer.PreviewScript);
            }
            catch (Exception ex)
            {
                // Highlighting is decoration. Without it the preview is plain but
                // still correct, so it must never fail initialisation.
                Log.Warn("Syntax highlighting could not be registered", ex);
            }

            // Clicks on task checkboxes in the preview come back as messages.
            PreviewView.CoreWebView2.WebMessageReceived += PreviewView_WebMessageReceived;

            // Link clicks come back as messages too (see FollowLink). A
            // middle-click or Shift+click would otherwise open a bare browser
            // window on the link; never allow that.
            PreviewView.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;

            // Every render is a NavigateToString, so the browser keeps a history
            // of old previews. Going "back" through it (a mouse back button the
            // page script did not catch, say) shows a stale page the app no
            // longer drives - its links and checkboxes stop working. Never allow
            // it; the page script turns those buttons into DevNotes' own Back /
            // Forward. The preview is always at the newest entry, so a history
            // move that gets this far can only be "back".
            PreviewView.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (args.NavigationKind != CoreWebView2NavigationKind.BackOrForward) return;
                args.Cancel = true;
                Dispatcher.BeginInvoke(GoBack);
            };

            // Large vendored scripts (Mermaid) are served from disk, not
            // injected into every render - see MarkdownRenderer.AssetHost.
            try
            {
                if (Directory.Exists(MarkdownRenderer.AssetFolder))
                    PreviewView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        MarkdownRenderer.AssetHost, MarkdownRenderer.AssetFolder,
                        CoreWebView2HostResourceAccessKind.Allow);
                else
                    Log.Warn($"Preview assets folder missing ({MarkdownRenderer.AssetFolder}) - diagrams will show as code");
            }
            catch (Exception ex)
            {
                Log.Warn("Preview assets could not be mapped - diagrams will show as code", ex);
            }

            _isWebViewReady = true;
            await RenderPreviewAsync();
        }
        catch (Exception ex)
        {
            Log.Error("The preview (WebView2) could not be initialised", ex);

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
        UpdateTaskProgress();
        await RenderPreviewAsync();
    }

    /// <summary>
    /// Renders the current source. The scroll position is kept while the same
    /// note is re-rendered; opening a different note starts at its top.
    /// </summary>
    private async Task RenderPreviewAsync(bool preserveScroll = true)
    {
        if (!_isWebViewReady) return;

        // Hidden: nothing to paint. Remember to render when it is shown again.
        if (PreviewPane.Visibility != Visibility.Visible)
        {
            _previewIsStale = true;
            return;
        }

        _previewIsStale = false;

        try
        {
            var scrollTop = preserveScroll ? await GetPreviewScrollTopAsync() : 0;
            var source = SourceBox.Text;
            var rendered = MarkdownRenderer.Render(source);
            var html = rendered.Html;

            // What the preview's checkboxes refer to - see PreviewView_WebMessageReceived.
            _renderedSource = source;
            _renderedTaskLines = rendered.TaskLines;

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

            // Opened from a link with a "#heading" on it.
            if (_pendingAnchor is { } anchor)
            {
                _pendingAnchor = null;
                await ScrollPreviewToAnchorAsync(anchor);
            }

            // A fresh page has lost the find highlights; put them back.
            await RefreshFindAfterRenderAsync();
        }
        catch (Exception ex)
        {
            // A failed render must never take the editor down; the next
            // keystroke will try again.
            Log.Warn("Preview render failed", ex);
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
            // Remembered on the page too: diagrams finish drawing after this
            // and grow the page, and then put the position back.
            await PreviewView.ExecuteScriptAsync($"window.__devnotesScrollTop = {invariant}; window.scrollTo(0, {invariant});");
        }
        catch (Exception)
        {
            // Scroll position is a nicety, never a reason to surface an error.
        }
    }

    // ---------------------------------------------------------------------
    // Note list and editor state
    // ---------------------------------------------------------------------

    /// <summary>
    /// Re-reads the note list from the server, filtered by the applied search.
    /// Returns false (having reported why) if the query failed, in which case
    /// the list on screen is left as it was.
    ///
    /// The open note stays open even when the search filters it out of the
    /// list - searching narrows what is listed; it never closes your work.
    /// </summary>
    private bool LoadNoteList(int? selectNoteId)
    {
        IReadOnlyList<NoteSummary> items;
        IReadOnlyList<Folder> folders;

        if (!IsConnected)
        {
            // Standalone editor: an empty (and disabled) list pane.
            _listLoadedAt = null;
            _searchedNotes = Array.Empty<NoteSummary>();
            _folders = Array.Empty<Folder>();
            RebuildFolderTree();
            ShowNotesInSelectedFolder(null);
            return true;
        }

        try
        {
            // Tag filtering is still Phase 2; the repository already takes it.
            items = Repository.List(_appliedSearch, null);
            folders = Repository.ListFolders();
        }
        catch (Exception ex)
        {
            ShowError("Could not load the note list", ex);
            return false;
        }

        _listLoadedAt = DateTime.Now;
        _searchedNotes = items;
        _folders = folders;
        RebuildFolderTree();
        ShowNotesInSelectedFolder(selectNoteId);
        return true;
    }

    /// <summary>
    /// Fills the note list from the last server read, narrowed to the folder
    /// selected in the tree. No round trip - picking a folder is instant.
    /// </summary>
    private void ShowNotesInSelectedFolder(int? selectNoteId)
    {
        var items = NotesInSelectedFolder();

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

        if (NoteList.SelectedItem is not null)
            NoteList.ScrollIntoView(NoteList.SelectedItem);

        UpdateSearchStatus(items);
        UpdateStatusBar();
    }

    private IReadOnlyList<NoteSummary> ListedNotes =>
        NoteList.ItemsSource as IReadOnlyList<NoteSummary> ?? Array.Empty<NoteSummary>();

    // ---------------------------------------------------------------------
    // Search
    // ---------------------------------------------------------------------

    private void Find_Click(object sender, RoutedEventArgs e) => FocusSearch();

    private void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = SearchBox.Text.Length > 0;
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        // Debounced like the preview: the query runs when typing pauses, not
        // once per keystroke over the VPN.
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SearchTimer_Tick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        ApplySearch();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when SearchBox.Text.Length > 0:
                e.Handled = true;
                ClearSearch();
                break;

            case Key.Enter:
                // Run now rather than waiting out the debounce.
                e.Handled = true;
                _searchTimer.Stop();
                ApplySearch();
                break;

            case Key.Down:
                e.Handled = true;
                _searchTimer.Stop();
                ApplySearch();
                FocusNoteList();
                break;
        }
    }

    /// <summary>
    /// Moves focus from the search box into the results so they can be walked
    /// with the arrow keys. With nothing selected yet, the first result is
    /// selected, which opens it through the usual unsaved-changes prompt.
    /// </summary>
    private void FocusNoteList()
    {
        if (ListedNotes.Count == 0) return;

        if (NoteList.SelectedIndex < 0) NoteList.SelectedIndex = 0;
        if (NoteList.SelectedIndex < 0) return;   // the unsaved-changes prompt was cancelled

        NoteList.UpdateLayout();   // the item containers may not exist yet after a new ItemsSource
        NoteList.ScrollIntoView(NoteList.SelectedItem);
        (NoteList.ItemContainerGenerator.ContainerFromIndex(NoteList.SelectedIndex) as ListBoxItem)?.Focus();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ClearSearch();
        SearchBox.Focus();
    }

    private void ClearSearch()
    {
        SearchBox.Clear();
        _searchTimer.Stop();
        ApplySearch();
    }

    /// <summary>Applies what is in the search box, if it differs from what the list shows.</summary>
    private void ApplySearch()
    {
        var text = SearchBox.Text.Trim();
        if (text == _appliedSearch) return;

        var previous = _appliedSearch;
        _appliedSearch = text;

        if (!LoadNoteList(OpenNoteId()))
        {
            // The list still shows the previous results. Put the applied search
            // back so it tells the truth, and so Enter or F5 retries.
            _appliedSearch = previous;
            SearchStatus.Text = "Search failed - press Enter or F5 to try again.";
            SearchStatus.Visibility = Visibility.Visible;
        }
    }

    private int? OpenNoteId() => _current.NoteId == 0 ? null : _current.NoteId;

    private void UpdateSearchStatus(IReadOnlyList<NoteSummary> items)
    {
        if (_appliedSearch.Length == 0)
        {
            SearchStatus.Text = string.Empty;
            SearchStatus.Visibility = Visibility.Collapsed;
            return;
        }

        var text = items.Count switch
        {
            0 => "No notes match",
            1 => "1 note matches",
            _ => $"{items.Count} notes match"
        };

        // Search is scoped to the selected folder (and its subfolders).
        var folder = SelectedFolderNode();
        text += folder is null || folder.Kind == FolderNodeKind.All ? "." : $" in {folder.Path}.";

        if (_current.NoteId != 0 && items.All(i => i.NoteId != _current.NoteId))
            text += " The open note is not among them.";

        SearchStatus.Text = text;
        SearchStatus.Visibility = Visibility.Visible;
    }

    // ---------------------------------------------------------------------
    // Refresh from the server
    // ---------------------------------------------------------------------

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshFromServer();

    /// <summary>
    /// Pulls the latest from SQL Server: the note list (honouring the search)
    /// and the open note.
    ///
    /// Refresh never discards unsaved work. If the open note moved on the
    /// other machine and there are no local edits, the new version is taken
    /// quietly. If there <i>are</i> local edits, the same conflict choice the
    /// save path offers is offered now - finding out at refresh time beats
    /// finding out on Friday's save.
    /// </summary>
    private void RefreshFromServer()
    {
        if (!IsConnected) return;

        // Whatever is typed in the search box counts, even mid-debounce.
        _searchTimer.Stop();
        _appliedSearch = SearchBox.Text.Trim();

        if (!LoadNoteList(OpenNoteId())) return;

        if (_current.NoteId == 0) return;   // a new, unsaved note has nothing on the server yet

        Note? fresh;
        try
        {
            fresh = Repository.Get(_current.NoteId);
        }
        catch (Exception ex)
        {
            ShowError("Could not re-read the open note", ex);
            return;
        }

        if (fresh is null)
        {
            if (_isDirty)
            {
                // Keep the text: saving a deleted note already turns into an
                // offer to save it as a new one.
                MessageBox.Show(this,
                    "The open note has been deleted on the other machine.\n\n" +
                    "Your unsaved text is still in the editor - save it to keep it as a new note.",
                    "DevNotes", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            MessageBox.Show(this,
                "The open note has been deleted on the other machine.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadIntoEditor(null);
            return;
        }

        if (fresh.RowVer.AsSpan().SequenceEqual(_current.RowVer.AsSpan()))
            return;   // unchanged on the server - leave the editor, caret and preview alone

        if (_isDirty)
        {
            var (title, content) = ReadEditor();
            try
            {
                ResolveConflict(title, content);
            }
            catch (Exception ex)
            {
                ShowError("Save failed - your text is still in the editor", ex);
            }
            return;
        }

        AdoptRefreshedNote(fresh);
    }

    /// <summary>
    /// Takes a newer server copy of the open note without losing your place:
    /// the caret and the preview's scroll position are kept (the caret is
    /// clamped, in case the note got shorter).
    /// </summary>
    private void AdoptRefreshedNote(Note fresh)
    {
        var caret = SourceBox.CaretIndex;

        _current = fresh;
        _currentTags = fresh.Tags;
        SetEditorText(fresh.Title, fresh.Content);
        _isDirty = false;

        SourceBox.CaretIndex = Math.Min(caret, SourceBox.Text.Length);

        UpdateStatusBar();
        _ = RenderPreviewAsync(preserveScroll: true);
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
        // Keep the preview's scroll only when this is the same note again; a
        // different note should open at its top, not wherever the last one was.
        var sameNote = note is not null && note.NoteId == _current.NoteId;

        SetEditorText(note?.Title ?? string.Empty, note?.Content ?? string.Empty);

        // A new note is filed in whichever folder is selected when it is started.
        _current = note ?? NewBlankNote(FolderForNewNote());
        _currentTags = _current.Tags;
        _currentFile = null;
        _isDirty = false;

        UpdateWindowTitle();
        UpdateStatusBar();
        _ = RenderPreviewAsync(preserveScroll: sameNote);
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

        UpdateTaskProgress();
    }

    // ---------------------------------------------------------------------
    // Save path and the staleness guard
    // ---------------------------------------------------------------------

    private void Save_Click(object sender, RoutedEventArgs e) => SaveNote();

    /// <summary>The editor's title and body as they would be saved.</summary>
    private (string Title, string Content) ReadEditor()
    {
        var title = (TitleBox.Text ?? string.Empty).Trim();
        if (title.Length == 0) title = "Untitled note";

        return (title, SourceBox.Text ?? string.Empty);
    }

    private bool SaveNote()
    {
        var (title, content) = ReadEditor();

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
        // A new note goes in the folder chosen when it was started; "save as
        // new" from a conflict files the copy alongside the original.
        var newNoteId = Repository.Create(title, content, _machineName, _currentTags, _current.FolderId);

        // A note opened from a file is now an ordinary database note; later
        // saves go to the database, not back to the file.
        _currentFile = null;
        UpdateWindowTitle();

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

                // SetEditorText suppresses TextChanged, so the debounced render
                // never fires - without this the preview keeps showing the
                // text that was just discarded.
                _ = RenderPreviewAsync();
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

    private void NewNote_Click(object sender, RoutedEventArgs e) => _ = StartNewNote();

    /// <returns>False if the user cancelled at the unsaved-changes prompt.</returns>
    private bool StartNewNote()
    {
        if (!ConfirmDiscardOrSave()) return false;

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
        return true;
    }

    private void Connections_Click(object sender, RoutedEventArgs e)
    {
        // A note that is not in any database (opened from a file, or written
        // while offline) belongs to neither connection, so it stays open
        // across the switch - connecting is how it gets saved as a note.
        var keepOpen = _current.NoteId == 0 && (_currentFile is not null || !IsConnected);
        if (!keepOpen && !ConfirmDiscardOrSave()) return;

        var app = (App)Application.Current;

        // False means either nothing changed, or the switch failed - in which
        // case the previous connection (or none) is still in force and App has
        // already reported why.
        if (!app.ManageConnections(this)) return;

        // Everything on screen came from the previous database.
        LoadNoteList(selectNoteId: null);
        if (keepOpen) _current.FolderId = null;   // a folder id from the old database means nothing here
        else SelectFirstListedNote();

        ApplyConnectionState();
    }

    /// <summary>
    /// Gives the user the chance to save before anything discards the editor's
    /// contents. Returns false only when they cancel.
    /// </summary>
    private bool ConfirmDiscardOrSave()
    {
        if (!_isDirty) return true;

        // A file note saves back to its file - leaving it never puts it in the
        // database behind the user's back. With no database, a new note can
        // only go to a file.
        var toFile = IsFileDocument || !IsConnected;
        var yes = !toFile ? "save them first"
            : _currentFile is not null && _current.NoteId == 0 ? $"save them to {Path.GetFileName(_currentFile)} first"
            : "save them to a file first";

        var answer = MessageBox.Show(this,
            $"This note has unsaved changes.\n\nYes: {yes}.\nNo: discard them.\nCancel: stay here.",
            "DevNotes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        return answer switch
        {
            MessageBoxResult.Yes => toFile ? SaveToFile(saveAs: false) : SaveNote(),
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
        var folder = FolderPath(_current.FolderId);
        var connected = IsConnected;
        StatusLeft.Text = IsFileDocument
            ? $"File: {_currentFile}" +
              (connected ? "   |   Not in the database - Save adds it as a note" : string.Empty)
            : _current.NoteId == 0
            ? $"Machine: {_machineName}   |   New note, not saved yet" +
              (!connected ? " - Ctrl+S saves it to a file"
               : folder is null ? string.Empty : $" - will be filed in {folder}")
            : $"Machine: {_machineName}" +
              (folder is null ? string.Empty : $"   |   In {folder}") +
              $"   |   Created {Timestamps.Format(_current.CreatedDate)} on {_current.CreatedOn}" +
              $"   |   Last edited {Timestamps.Format(_current.EditedDate)} on {_current.EditedOn}";

        // Which database these notes are coming from - two machines, and more
        // than one target once the connection manager is in play.
        StatusConnection.Text = connected
            ? ((App)Application.Current).ActiveProfile?.Describe() ?? string.Empty
            : "Not connected - standalone editor";

        // How stale the list might be - the other machine does not push changes.
        if (_listLoadedAt is { } loadedAt)
            StatusConnection.Text += $"   |   Refreshed {loadedAt:HH:mm}";

        StatusRight.Text = _isDirty ? "Unsaved changes" : "Saved";
        StatusRight.Foreground = (Brush)FindResource(_isDirty ? "AccentBrush" : "SubtleTextBrush");
        UpdateFileSaveButton();
    }

    private void ShowError(string what, Exception ex)
    {
        Log.Error(what, ex);

        MessageBox.Show(this, $"{what}.\n\n{ex.Message}\n\nDetails were written to:\n{Log.CurrentLogPath}",
            "DevNotes", MessageBoxButton.OK, MessageBoxImage.Warning);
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
        // Only while both panes are visible: with one hidden its column is
        // zero-width, and storing that would lose the split the user had chosen
        // once both are shown again.
        if (_settings.EditorPaneVisible && _settings.PreviewPaneVisible)
        {
            var paneWidth = ListColumn.ActualWidth + SourceColumn.ActualWidth + PreviewColumn.ActualWidth;
            if (paneWidth > 0)
            {
                _settings.ListColumnRatio = ListColumn.ActualWidth / paneWidth;
                _settings.SourceColumnRatio = SourceColumn.ActualWidth / paneWidth;
                _settings.PreviewColumnRatio = PreviewColumn.ActualWidth / paneWidth;
            }
        }

        // Offline the tree is empty; capturing it would forget which folders
        // were open and selected.
        if (IsConnected) CaptureFolderPaneSettings();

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