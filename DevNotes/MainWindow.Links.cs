using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using DevNotes.Diagnostics;
using DevNotes.Transfer;

namespace DevNotes;

/// <summary>
/// Following links in the preview, going back, and taking files handed over
/// by a second DevNotes launch (see <see cref="SingleInstance"/>).
///
/// A link to a .md file opens it the same way a double-click does - as an
/// unsaved note, nothing written to the database. Relative links resolve
/// against the folder of the file that is open, so a folder of docs that link
/// to each other can be browsed. Web links open in the browser. Nothing else
/// is opened: a link is text in a note, and running whatever a link points at
/// (a .bat, an .exe) is not something a click in a preview should do.
/// </summary>
public partial class MainWindow
{
    /// <summary>Files left by following links, most recent on top - Alt+Left goes back.</summary>
    private readonly Stack<string> _linkHistory = new();

    /// <summary>Files left by going Back, so Forward can return to them.</summary>
    private readonly Stack<string> _forwardHistory = new();

    /// <summary>"#heading" from the link that opened the file, scrolled to once it has rendered.</summary>
    private string? _pendingAnchor;

    /// <summary>A file handed over while a dialog was open; opened when it closes.</summary>
    private string? _pendingHandOff;

    // ---------------------------------------------------------------------
    // Links
    // ---------------------------------------------------------------------

    private void FollowLink(string href)
    {
        href = href.Trim();
        if (href.Length == 0) return;

        try
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute) && !IsDrivePath(href))
            {
                if (absolute.Scheme is "http" or "https" or "mailto")
                {
                    Process.Start(new ProcessStartInfo(absolute.AbsoluteUri) { UseShellExecute = true });
                    Flash($"Opened {absolute.AbsoluteUri} in your browser.");
                    return;
                }

                if (!absolute.IsFile)
                {
                    Flash($"DevNotes does not open \"{absolute.Scheme}:\" links.");
                    return;
                }

                OpenLinkedFile(absolute.LocalPath, Anchor(absolute.Fragment));
                return;
            }

            // Relative (or a bare C:\ path): split off "#anchor" and "?query",
            // undo %20 and friends, then resolve against the open file's folder.
            var hash = href.IndexOf('#');
            var anchor = hash >= 0 ? Anchor(href[hash..]) : null;
            var pathPart = hash >= 0 ? href[..hash] : href;
            var query = pathPart.IndexOf('?');
            if (query >= 0) pathPart = pathPart[..query];
            pathPart = Uri.UnescapeDataString(pathPart).Replace('/', Path.DirectorySeparatorChar);

            if (pathPart.Length == 0) return;   // "#anchor" alone - the preview scrolls itself

            string path;
            if (Path.IsPathRooted(pathPart) && IsDrivePath(pathPart))
            {
                path = pathPart;
            }
            else
            {
                if (LinkBaseDirectory() is not { } baseDirectory)
                {
                    Flash("Relative links can only be followed from a note opened from a file - this note has no folder to resolve them against.");
                    return;
                }

                path = Path.Combine(baseDirectory, pathPart.TrimStart(Path.DirectorySeparatorChar));
            }

            OpenLinkedFile(Path.GetFullPath(path), anchor);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not follow link \"{href}\"", ex);
            Flash($"Could not follow the link \"{href}\" - {ex.Message}");
        }
    }

    private static bool IsDrivePath(string text) =>
        text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && (text[2] == '\\' || text[2] == '/');

    private static string? Anchor(string fragment)
    {
        var anchor = Uri.UnescapeDataString(fragment.TrimStart('#'));
        return anchor.Length == 0 ? null : anchor;
    }

    /// <summary>The folder relative links resolve against: the open file's, if there is one.</summary>
    private string? LinkBaseDirectory() =>
        IsFileDocument ? Path.GetDirectoryName(_currentFile) : null;

    private void OpenLinkedFile(string path, string? anchor)
    {
        // A link to a folder: its README, as GitHub shows it.
        if (Directory.Exists(path))
        {
            var readme = new[] { "README.md", "readme.md", "index.md" }
                .Select(name => Path.Combine(path, name))
                .FirstOrDefault(File.Exists);
            if (readme is null)
            {
                Flash($"{path} is a folder with no README.md to open.");
                return;
            }
            path = readme;
        }

        if (!File.Exists(path))
        {
            Flash($"Link target not found: {path}");
            return;
        }

        if (!MarkdownTransfer.IsMarkdownFile(path))
        {
            Flash($"{Path.GetFileName(path)} is not a markdown file - DevNotes only opens links to .md files.");
            return;
        }

        // The same file: just move to the heading.
        if (IsFileDocument && string.Equals(Path.GetFullPath(_currentFile!), path, StringComparison.OrdinalIgnoreCase))
        {
            if (anchor is not null) _ = ScrollPreviewToAnchorAsync(anchor);
            return;
        }

        var from = IsFileDocument ? _currentFile : null;
        if (!ConfirmDiscardOrSave()) return;

        _pendingAnchor = anchor;
        if (!OpenFile(path))
        {
            _pendingAnchor = null;
            return;
        }

        // A new link starts a new branch: there is nothing to go forward to.
        if (from is not null) _linkHistory.Push(from);
        _forwardHistory.Clear();
        UpdateBackCommand();
        Flash($"Opened {path}" + (_linkHistory.Count > 0 ? "   |   ◀ / Alt+Left goes back" : string.Empty));
    }

    private async Task ScrollPreviewToAnchorAsync(string anchor)
    {
        if (!_isWebViewReady) return;
        try
        {
            // Markdig's heading ids are lower-case with dashes; try the anchor
            // as written first, then that form.
            var asWritten = JsonSerializer.Serialize(anchor);
            var normalised = JsonSerializer.Serialize(anchor.Trim().ToLowerInvariant().Replace(' ', '-'));
            await PreviewView.ExecuteScriptAsync(
                $"(function(){{var t=document.getElementById({asWritten})||document.getElementById({normalised});if(t)t.scrollIntoView();}})();");
        }
        catch (Exception ex)
        {
            Log.Warn("Could not scroll the preview to an anchor", ex);
        }
    }

    // ---------------------------------------------------------------------
    // Back and forward (toolbar arrows, Alt+Left / Alt+Right, mouse buttons)
    // ---------------------------------------------------------------------

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void Forward_Click(object sender, RoutedEventArgs e) => GoForward();

    private void GoBack() => Step(_linkHistory, _forwardHistory, "Back to");

    private void GoForward() => Step(_forwardHistory, _linkHistory, "Forward to");

    /// <summary>
    /// Opens the top of <paramref name="from"/>, leaving the current file on
    /// <paramref name="to"/> so the opposite direction returns to it. Entries
    /// whose file has since gone are skipped.
    /// </summary>
    private void Step(Stack<string> from, Stack<string> to, string verb)
    {
        if (from.Count == 0) return;
        if (!ConfirmDiscardOrSave()) return;

        var leaving = IsFileDocument ? _currentFile : null;
        while (from.Count > 0)
        {
            var path = from.Pop();
            if (File.Exists(path) && OpenFile(path))
            {
                if (leaving is not null) to.Push(leaving);
                Flash($"{verb} {path}");
                break;
            }
        }

        UpdateBackCommand();
    }

    private void UpdateBackCommand()
    {
        var canBack = _linkHistory.Count > 0;
        var canForward = _forwardHistory.Count > 0;

        BackMenuItem.IsEnabled = canBack;
        ForwardMenuItem.IsEnabled = canForward;
        BackButton.IsEnabled = canBack;
        ForwardButton.IsEnabled = canForward;

        BackButton.ToolTip = canBack
            ? $"Back to {Path.GetFileName(_linkHistory.Peek())} (Alt+Left, or the mouse's back button)"
            : "Back - after following a link (Alt+Left)";
        ForwardButton.ToolTip = canForward
            ? $"Forward to {Path.GetFileName(_forwardHistory.Peek())} (Alt+Right, or the mouse's forward button)"
            : "Forward (Alt+Right)";
    }

    /// <summary>A file opened some other way starts a new trail.</summary>
    private void ClearLinkHistory()
    {
        _linkHistory.Clear();
        _forwardHistory.Clear();
        UpdateBackCommand();
    }

    /// <summary>The mouse's back / forward buttons over the window (the preview's own are caught by its script).</summary>
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1)
        {
            e.Handled = true;
            GoBack();
        }
        else if (e.ChangedButton == MouseButton.XButton2)
        {
            e.Handled = true;
            GoForward();
        }
    }

    // ---------------------------------------------------------------------
    // A file handed over by a second launch
    // ---------------------------------------------------------------------

    /// <summary>
    /// Called (on the UI thread) when another DevNotes launch passed this one
    /// a file - a double-click while DevNotes was already open.
    /// </summary>
    public void OpenHandedOffFile(string path)
    {
        BringToFront();

        // Mid-dialog (a message box, the connection manager...) the file waits
        // until the dialog closes rather than stacking a prompt on top of it.
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal)
        {
            var waiting = _pendingHandOff is not null;
            _pendingHandOff = path;
            if (!waiting) _ = WaitForDialogsThenOpenAsync();
            return;
        }

        if (!ConfirmDiscardOrSave()) return;

        ClearLinkHistory();
        OpenFile(path);
    }

    private async Task WaitForDialogsThenOpenAsync()
    {
        while (System.Windows.Interop.ComponentDispatcher.IsThreadModal)
            await Task.Delay(300);

        var path = _pendingHandOff;
        _pendingHandOff = null;
        if (path is not null) OpenHandedOffFile(path);
    }

    private void BringToFront()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (WindowState == WindowState.Minimized && handle != IntPtr.Zero)
            NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);   // back to maximised if it was

        Activate();
        // Windows only lets a process take the foreground in limited cases; the
        // launching process granted it (AllowSetForegroundWindow), and the
        // Topmost flip is the usual belt and braces.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private static class NativeMethods
    {
        public const int SW_RESTORE = 9;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
