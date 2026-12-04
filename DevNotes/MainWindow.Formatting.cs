using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DevNotes.Diagnostics;
using DevNotes.Editing;
using DevNotes.Rendering;
using Microsoft.Web.WebView2.Core;

namespace DevNotes;

/// <summary>
/// The formatting toolbar above the markdown editor: select text, click to
/// format. The markdown itself is produced by <see cref="MarkdownFormatter"/>;
/// this file only wires buttons and shortcuts to it and applies the result.
/// </summary>
public partial class MainWindow
{
    /// <summary>Code block languages offered by the ▾ menu. Empty = no language (plain text).</summary>
    private static readonly string[] CodeLanguages =
        { "sql", "powershell", "csharp", "json", "xml", "bash", "text" };

    /// <summary>Set while the type picker is updated to match the caret, so that is not taken as a choice.</summary>
    private bool _isSyncingBlockType;

    private void InitialiseFormatBar()
    {
        foreach (var language in CodeLanguages)
        {
            var item = new MenuItem { Header = language, IsCheckable = true };
            item.Click += (_, _) =>
            {
                _settings.CodeBlockLanguage = language;
                UpdateCodeBlockTooltip();
                ApplyFormat((t, s, l) => MarkdownFormatter.ToggleCodeBlock(t, s, l, CodeFenceLanguage()));
            };
            CodeLanguageMenu.Items.Add(item);
        }

        CodeLanguageMenu.Placement = PlacementMode.Bottom;
        CodeLanguageMenu.PlacementTarget = CodeLanguageButton;
        UpdateCodeBlockTooltip();
        SyncBlockTypePicker();
    }

    private string CodeFenceLanguage() =>
        _settings.CodeBlockLanguage == "text" ? string.Empty : _settings.CodeBlockLanguage;

    private void UpdateCodeBlockTooltip()
    {
        CodeBlockButton.ToolTip = $"Code block ({_settings.CodeBlockLanguage}) - ▾ to change the language";
        foreach (MenuItem item in CodeLanguageMenu.Items)
            item.IsChecked = (string)item.Header == _settings.CodeBlockLanguage;
    }

    /// <summary>
    /// Applies one formatting operation to the editor as a single replacement,
    /// grouped into one undo step, then puts focus back so typing carries on.
    /// The edit raises TextChanged as normal, so the note is marked unsaved and
    /// the preview re-renders.
    /// </summary>
    private void ApplyFormat(Func<string, int, int, TextEdit> operation)
    {
        if (SourcePane.Visibility != Visibility.Visible) return;

        ApplyEdit(operation(SourceBox.Text, SourceBox.SelectionStart, SourceBox.SelectionLength), focusEditor: true);
    }

    /// <summary>
    /// For keys the editor would otherwise handle itself (Enter, Tab, Alt+arrows):
    /// applies the edit if the operation claims the key, and says whether it did.
    /// </summary>
    private bool TryApplyFormat(Func<string, int, int, TextEdit?> operation)
    {
        var edit = operation(SourceBox.Text, SourceBox.SelectionStart, SourceBox.SelectionLength);
        if (edit is null) return false;

        ApplyEdit(edit.Value, focusEditor: true);
        return true;
    }

    private void ApplyEdit(TextEdit edit, bool focusEditor)
    {
        var text = SourceBox.Text;

        SourceBox.BeginChange();
        try
        {
            if (text.Substring(edit.Start, edit.Length) != edit.Replacement)
            {
                SourceBox.Select(edit.Start, edit.Length);
                SourceBox.SelectedText = edit.Replacement;
            }

            SourceBox.Select(edit.SelectionStart, edit.SelectionLength);
        }
        finally
        {
            SourceBox.EndChange();
        }

        if (focusEditor) SourceBox.Focus();
    }

    /// <summary>Editor-only shortcuts, called from the window's key handler with Ctrl held.</summary>
    private bool HandleFormatShortcut(Key key)
    {
        switch (key)
        {
            case Key.B: ApplyFormat(MarkdownFormatter.ToggleBold); return true;
            case Key.I: ApplyFormat(MarkdownFormatter.ToggleItalic); return true;
            case Key.K: ApplyFormat(MarkdownFormatter.InsertLink); return true;
            case Key.D0 or Key.NumPad0: SetBlockKind(BlockKind.Paragraph); return true;
            case Key.D1 or Key.NumPad1: SetBlockKind(BlockKind.Heading1); return true;
            case Key.D2 or Key.NumPad2: SetBlockKind(BlockKind.Heading2); return true;
            case Key.D3 or Key.NumPad3: SetBlockKind(BlockKind.Heading3); return true;
            case Key.Enter: ApplyFormat(MarkdownFormatter.ToggleTaskDone); return true;
            case Key.Oem1: InsertDate(); return true;   // Ctrl+; - the ; key on UK and US layouts
            default: return false;
        }
    }

    private void SetBlockKind(BlockKind kind) =>
        ApplyFormat((t, s, l) => MarkdownFormatter.SetBlockKind(t, s, l, kind, toggle: false));

    private void ToggleBlockKind(BlockKind kind) =>
        ApplyFormat((t, s, l) => MarkdownFormatter.SetBlockKind(t, s, l, kind, toggle: true));

    private void FormatBold_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleBold);
    private void FormatItalic_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleItalic);
    private void FormatStrike_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleStrikethrough);
    private void FormatInlineCode_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleInlineCode);
    private void FormatBullets_Click(object sender, RoutedEventArgs e) => ToggleBlockKind(BlockKind.Bullet);
    private void FormatNumbers_Click(object sender, RoutedEventArgs e) => ToggleBlockKind(BlockKind.Numbered);
    private void FormatTasks_Click(object sender, RoutedEventArgs e) => ToggleBlockKind(BlockKind.Task);
    private void FormatQuote_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleQuote);
    private void FormatLink_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.InsertLink);
    private void FormatTable_Click(object sender, RoutedEventArgs e) =>
        ApplyFormat((t, s, _) => MarkdownFormatter.InsertTable(t, s));
    private void FormatRule_Click(object sender, RoutedEventArgs e) =>
        ApplyFormat((t, s, _) => MarkdownFormatter.InsertHorizontalRule(t, s));

    private void FormatCodeBlock_Click(object sender, RoutedEventArgs e) =>
        ApplyFormat((t, s, l) => MarkdownFormatter.ToggleCodeBlock(t, s, l, CodeFenceLanguage()));

    private void CodeLanguage_Click(object sender, RoutedEventArgs e) => CodeLanguageMenu.IsOpen = true;

    private void FormatTaskDone_Click(object sender, RoutedEventArgs e) => ApplyFormat(MarkdownFormatter.ToggleTaskDone);

    private void FormatDate_Click(object sender, RoutedEventArgs e) => InsertDate();

    /// <summary>Today's date as yyyy-MM-dd - sortable, unambiguous, and what a dev log wants.</summary>
    private void InsertDate() =>
        ApplyFormat((t, s, l) => MarkdownFormatter.InsertText(t, s, l,
            DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));

    // ---------------------------------------------------------------------
    // To-do lists: list keys in the editor, clickable checkboxes, progress
    // ---------------------------------------------------------------------

    /// <summary>
    /// Enter continues a list, Tab / Shift+Tab nest and un-nest items, and
    /// Alt+Up / Alt+Down move lines. Each falls back to the editor's normal
    /// behaviour when it does not apply (Enter on a plain line, Tab on a
    /// non-list line, and so on).
    /// </summary>
    private void SourceBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = e.KeyboardDevice.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        e.Handled = (key, modifiers) switch
        {
            (Key.Enter, ModifierKeys.None) when SourceBox.SelectionLength == 0 =>
                TryApplyFormat((t, s, _) => MarkdownFormatter.ContinueList(t, s)),
            (Key.Tab, ModifierKeys.None) =>
                TryApplyFormat((t, s, l) => MarkdownFormatter.Indent(t, s, l, outdent: false)),
            (Key.Tab, ModifierKeys.Shift) =>
                TryApplyFormat((t, s, l) => MarkdownFormatter.Indent(t, s, l, outdent: true)) || true,
            (Key.Up, ModifierKeys.Alt) =>
                TryApplyFormat((t, s, l) => MarkdownFormatter.MoveLines(t, s, l, up: true)) || true,
            (Key.Down, ModifierKeys.Alt) =>
                TryApplyFormat((t, s, l) => MarkdownFormatter.MoveLines(t, s, l, up: false)) || true,
            _ => false
        };
    }

    /// <summary>The source text the preview last rendered, and its checkbox-to-line map.</summary>
    private string? _renderedSource;
    private IReadOnlyList<int> _renderedTaskLines = Array.Empty<int>();

    /// <summary>
    /// A checkbox was clicked in the preview. The tick is made in the markdown
    /// - "[ ]" becomes "[x]" on that line - as an ordinary, undoable edit, so
    /// the note shows as unsaved like any other change. Works with the editor
    /// hidden too, which makes the preview-only view a usable checklist.
    ///
    /// Ignored if the text has moved on since that render (mid-debounce): the
    /// index would point at the wrong line. The re-render fixes it.
    /// </summary>
    private void PreviewView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            var kind = root.GetProperty("kind").GetString();
            if (kind == "link")
            {
                FollowLink(root.GetProperty("href").GetString() ?? string.Empty);
                return;
            }
            if (kind == "nav")
            {
                if (root.GetProperty("dir").GetString() == "forward") GoForward();
                else GoBack();
                return;
            }
            if (kind != "task") return;

            var index = root.GetProperty("index").GetInt32();
            var text = SourceBox.Text;
            if (text != _renderedSource || index < 0 || index >= _renderedTaskLines.Count)
            {
                _ = RenderPreviewAsync();
                return;
            }

            var edit = MarkdownFormatter.ToggleTaskOnLine(
                text, _renderedTaskLines[index], SourceBox.SelectionStart, SourceBox.SelectionLength);
            if (edit is null)
            {
                _ = RenderPreviewAsync();
                return;
            }

            ApplyEdit(edit.Value, focusEditor: false);

            // Show the tick now rather than after the typing debounce.
            _previewTimer.Stop();
            UpdateTaskProgress();
            _ = RenderPreviewAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Preview checkbox click could not be applied", ex);
        }
    }

    /// <summary>"Tasks 3/7" in the status bar while the note has any task items.</summary>
    private void UpdateTaskProgress()
    {
        var (done, total) = MarkdownRenderer.CountTasks(SourceBox.Text);

        StatusTasks.Text = total == 0 ? string.Empty : $"Tasks {done}/{total}";
        StatusTasks.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusTasks.Foreground = (System.Windows.Media.Brush)FindResource(
            total > 0 && done == total ? "SuccessBrush" : "SubtleTextBrush");
        StatusTasks.ToolTip = total == 0 ? null : $"{done} of {total} task items ticked ({100 * done / total}%)";
    }

    // ---------------------------------------------------------------------
    // Type picker (Normal text / Heading 1-3), kept in step with the caret
    // ---------------------------------------------------------------------

    private void BlockTypePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingBlockType || BlockTypePicker.SelectedIndex < 0) return;

        SetBlockKind(BlockTypePicker.SelectedIndex switch
        {
            1 => BlockKind.Heading1,
            2 => BlockKind.Heading2,
            3 => BlockKind.Heading3,
            _ => BlockKind.Paragraph
        });
    }

    private void SourceBox_SelectionChanged(object sender, RoutedEventArgs e) => SyncBlockTypePicker();

    private void SyncBlockTypePicker()
    {
        var kind = MarkdownFormatter.BlockKindAt(SourceBox.Text, SourceBox.SelectionStart);

        _isSyncingBlockType = true;
        try
        {
            // Lists and quotes are "normal text" as far as headings go; levels
            // 4-6 have no entry, so the picker shows blank for them.
            BlockTypePicker.SelectedIndex = kind switch
            {
                BlockKind.Heading1 => 1,
                BlockKind.Heading2 => 2,
                BlockKind.Heading3 => 3,
                BlockKind.Heading4 or BlockKind.Heading5 or BlockKind.Heading6 => -1,
                _ => 0
            };
        }
        finally
        {
            _isSyncingBlockType = false;
        }
    }
}
