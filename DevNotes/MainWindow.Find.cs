using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevNotes.Diagnostics;
using Microsoft.Web.WebView2.Core;

namespace DevNotes;

/// <summary>
/// Find in this note (Ctrl+F), and the preview's right-click menu.
///
/// One find bar serves both panes at once: the editor selects its current
/// match, the preview highlights every match and marks the current one. The
/// two keep their own place, because the markdown and the rendered text do
/// not match one for one (link targets, ** markers and so on). A hidden pane is
/// not searched.
/// </summary>
public partial class MainWindow
{
    private readonly List<int> _editorMatches = new();
    private int _editorMatchIndex = -1;
    private string? _editorFindKey;
    private (int Count, int Index) _previewFind = (0, -1);
    private int _findRun;

    private bool IsFindOpen => FindBar.Visibility == Visibility.Visible;

    private bool EditorShown => SourcePane.Visibility == Visibility.Visible;

    private bool PreviewShown => PreviewPane.Visibility == Visibility.Visible && _isWebViewReady;

    // ---------------------------------------------------------------------
    // Opening and closing
    // ---------------------------------------------------------------------

    private void FindInNote_Click(object sender, RoutedEventArgs e) => OpenFindBar();

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFindBar();

    /// <summary>
    /// Shows the bar and focuses it. Text selected in the editor or the
    /// preview (one line of it) becomes the search, as in most editors.
    /// </summary>
    private async void OpenFindBar()
    {
        string? seed = null;
        if (SourceBox.IsKeyboardFocused && SourceBox.SelectionLength is > 0 and <= 200)
            seed = SourceBox.SelectedText;
        else if (!SourceBox.IsKeyboardFocused && !FindBox.IsKeyboardFocused && PreviewShown)
            // WPF does not reliably report focus inside the WebView, so when
            // the editor is not focused, whatever is selected in the preview counts.
            seed = await GetPreviewSelectionAsync();

        if (seed is not null && (seed.Contains('\n') || seed.Trim().Length == 0)) seed = null;

        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus();

        if (seed is not null && seed != FindBox.Text)
            FindBox.Text = seed; // TextChanged runs the search
        else
            await RunFindAsync(0, reveal: true);

        FindBox.SelectAll();
    }

    private void CloseFindBar()
    {
        if (!IsFindOpen) return;

        FindBar.Visibility = Visibility.Collapsed;
        _editorFindKey = null;
        _ = ClearPreviewFindAsync();

        if (EditorShown) SourceBox.Focus();
        else PreviewView.Focus();
    }

    // ---------------------------------------------------------------------
    // Find bar events
    // ---------------------------------------------------------------------

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsFindOpen) _ = RunFindAsync(0, reveal: true);
    }

    private void FindOption_Changed(object sender, RoutedEventArgs e)
    {
        if (IsFindOpen) _ = RunFindAsync(0, reveal: true);
    }

    private void FindNext_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(+1, reveal: true);

    private void FindPrevious_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(-1, reveal: true);

    private void FindBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                _ = RunFindAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1, reveal: true);
                break;
            case Key.Escape:
                e.Handled = true;
                CloseFindBar();
                break;
        }
    }

    /// <summary>F3 / Shift+F3 from anywhere: open the bar, or move along.</summary>
    private void FindStep(int step)
    {
        if (!IsFindOpen || FindBox.Text.Length == 0)
        {
            OpenFindBar();
            return;
        }
        _ = RunFindAsync(step, reveal: true);
    }

    // ---------------------------------------------------------------------
    // Searching
    // ---------------------------------------------------------------------

    /// <param name="step">+1 next, -1 previous, 0 stay (a new search starts at
    /// the first match; a refresh keeps the current one).</param>
    /// <param name="reveal">Select / scroll to the current match. A refresh
    /// after the note re-renders passes false, so it does not move anything.</param>
    private async Task RunFindAsync(int step, bool reveal)
    {
        var run = ++_findRun;
        var query = IsFindOpen ? FindBox.Text : string.Empty;
        var matchCase = FindMatchCase.IsChecked == true;

        FindInEditor(query, matchCase, step, reveal && EditorShown);

        if (PreviewShown)
        {
            var result = await FindInPreviewAsync(query, matchCase, step, reveal);
            if (run != _findRun) return; // a newer search has taken over
            _previewFind = result;
        }
        else
        {
            _previewFind = (0, -1);
        }

        UpdateFindStatus(query);
    }

    private void FindInEditor(string query, bool matchCase, int step, bool reveal)
    {
        _editorMatches.Clear();
        if (query.Length == 0 || !EditorShown)
        {
            _editorMatchIndex = -1;
            _editorFindKey = null;
            return;
        }

        var text = SourceBox.Text ?? string.Empty;
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (var i = text.IndexOf(query, comparison); i >= 0 && _editorMatches.Count < 10000;
             i = text.IndexOf(query, i + query.Length, comparison))
            _editorMatches.Add(i);

        var count = _editorMatches.Count;
        var key = query + "\u0001" + matchCase;

        if (count == 0)
        {
            _editorMatchIndex = -1;
        }
        else if (key != _editorFindKey)
        {
            // A new search starts from the cursor, not the top of the note.
            var from = SourceBox.SelectionStart;
            var next = _editorMatches.FindIndex(m => m >= from);
            _editorMatchIndex = next < 0 ? 0 : next;
        }
        else if (step != 0)
        {
            _editorMatchIndex = _editorMatchIndex < 0
                ? (step > 0 ? 0 : count - 1)
                : ((_editorMatchIndex + step) % count + count) % count;
        }
        else
        {
            _editorMatchIndex = Math.Clamp(_editorMatchIndex, 0, count - 1);
        }

        _editorFindKey = key;

        if (reveal && _editorMatchIndex >= 0)
        {
            var start = _editorMatches[_editorMatchIndex];
            SourceBox.Select(start, query.Length);
            var line = SourceBox.GetLineIndexFromCharacterIndex(start);
            if (line >= 0) SourceBox.ScrollToLine(line);
        }
    }

    private async Task<(int Count, int Index)> FindInPreviewAsync(string query, bool matchCase, int step, bool reveal)
    {
        try
        {
            var script = "window.__devnotesFind ? window.__devnotesFind("
                         + JsonSerializer.Serialize(query) + ", "
                         + (matchCase ? "true" : "false") + ", "
                         + step + ", "
                         + (reveal ? "true" : "false") + ") : null";
            var json = await PreviewView.ExecuteScriptAsync(script);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (0, -1);
            return (doc.RootElement.GetProperty("count").GetInt32(), doc.RootElement.GetProperty("index").GetInt32());
        }
        catch (Exception ex)
        {
            Log.Warn("Find in preview failed", ex);
            return (0, -1);
        }
    }

    private async Task ClearPreviewFindAsync()
    {
        if (!_isWebViewReady) return;
        await FindInPreviewAsync(string.Empty, false, 0, false);
    }

    /// <summary>After each render: the new page has no highlights yet.</summary>
    private async Task RefreshFindAfterRenderAsync()
    {
        if (IsFindOpen && FindBox.Text.Length > 0) await RunFindAsync(0, reveal: false);
    }

    private void UpdateFindStatus(string query)
    {
        if (query.Length == 0)
        {
            FindStatus.Text = string.Empty;
            return;
        }

        static string Part(string pane, int count, int index) =>
            count == 0 ? $"{pane}: none" : $"{pane}: {index + 1} of {count}";

        var parts = new List<string>();
        if (EditorShown) parts.Add(Part("Editor", _editorMatches.Count, _editorMatchIndex));
        if (PreviewShown) parts.Add(Part("Preview", _previewFind.Count, _previewFind.Index));

        var none = _editorMatches.Count == 0 && _previewFind.Count == 0;
        FindStatus.Text = none ? "No matches" : string.Join("   ·   ", parts);
        FindStatus.Foreground = (System.Windows.Media.Brush)FindResource(none ? "AccentBrush" : "SubtleTextBrush");
    }

    private async Task<string?> GetPreviewSelectionAsync()
    {
        try
        {
            var json = await PreviewView.ExecuteScriptAsync("window.getSelection ? window.getSelection().toString() : ''");
            return JsonSerializer.Deserialize<string>(json);
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Preview right-click menu
    // ---------------------------------------------------------------------

    /// <summary>The item names of the last preview menu shown (for tests).</summary>
    internal IReadOnlyList<string> LastPreviewMenu { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Replaces the browser's menu (Back, Reload, Save as, Print... none of
    /// which mean anything for a rendered note) with Copy, Select all and Find.
    /// Copy is the browser's own item when there is a selection, so what lands
    /// on the clipboard keeps its formatting for Word or Outlook, as Ctrl+C does.
    /// </summary>
    private void PreviewView_ContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        try
        {
            var environment = PreviewView.CoreWebView2.Environment;
            var items = e.MenuItems;
            var nativeCopy = items.FirstOrDefault(i => i.Name == "copy");

            items.Clear();

            if (nativeCopy is not null)
            {
                items.Add(nativeCopy);
            }
            else
            {
                var copy = environment.CreateContextMenuItem("Copy", null, CoreWebView2ContextMenuItemKind.Command);
                copy.IsEnabled = e.ContextMenuTarget.HasSelection;
                copy.CustomItemSelected += (_, _) =>
                    Dispatcher.BeginInvoke(() => _ = PreviewView.ExecuteScriptAsync("document.execCommand('copy')"));
                items.Add(copy);
            }

            var selectAll = environment.CreateContextMenuItem("Select all", null, CoreWebView2ContextMenuItemKind.Command);
            selectAll.CustomItemSelected += (_, _) =>
                Dispatcher.BeginInvoke(() => _ = PreviewView.ExecuteScriptAsync(
                    "window.getSelection().selectAllChildren(document.body)"));
            items.Add(selectAll);

            items.Add(environment.CreateContextMenuItem(string.Empty, null, CoreWebView2ContextMenuItemKind.Separator));

            var find = environment.CreateContextMenuItem("Find in note...    Ctrl+F", null, CoreWebView2ContextMenuItemKind.Command);
            find.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(OpenFindBar);
            items.Add(find);

            LastPreviewMenu = items.Select(i => i.Kind == CoreWebView2ContextMenuItemKind.Separator
                ? "-"
                : $"{i.Label}{(i.IsEnabled ? "" : " (disabled)")}").ToList();
        }
        catch (Exception ex)
        {
            // Never leave the browser's full menu up by accident.
            Log.Warn("Preview context menu failed", ex);
            e.Handled = true;
        }
    }
}
