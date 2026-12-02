using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevNotes.Data;
using DevNotes.Diagnostics;
using DevNotes.Templates;
using DevNotes.Transfer;
using Microsoft.Win32;

namespace DevNotes;

/// <summary>What the main window should do when the dialog closes.</summary>
public enum TemplateAction
{
    None,
    NewNote,
    InsertAtCursor
}

/// <summary>
/// Lists the templates in the connected database, shows their raw markdown,
/// and manages them: save the current note as one, rename, delete, import and
/// export .md files. Using a template (new note / insert) is handed back to
/// the main window, which owns the editor.
/// </summary>
public partial class TemplatesDialog : Window
{
    private readonly NoteRepository _repository;
    private readonly string _machineName;
    private readonly string _currentTitle;
    private readonly string _currentContent;

    public TemplateAction Action { get; private set; } = TemplateAction.None;

    public NoteTemplate? ChosenTemplate { get; private set; }

    public TemplatesDialog(NoteRepository repository, string machineName, string currentTitle, string currentContent, bool canInsert)
    {
        InitializeComponent();

        _repository = repository;
        _machineName = machineName;
        _currentTitle = currentTitle;
        _currentContent = currentContent;

        InsertButton.Visibility = canInsert ? Visibility.Visible : Visibility.Collapsed;
        HelpText.Text = TemplateText.PlaceholderHelp +
                        " Export writes .md files marked as templates, so they import as templates into another database.";

        Reload(selectName: null);
    }

    private IReadOnlyList<NoteTemplate> SelectedTemplates =>
        TemplateList.SelectedItems.Cast<NoteTemplate>().ToList();

    private void Reload(string? selectName)
    {
        try
        {
            var templates = _repository.ListTemplates();
            TemplateList.ItemsSource = templates;
            TemplateList.SelectedItem = templates.FirstOrDefault(t => t.Name == selectName) ?? templates.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ShowError("Could not load the templates", ex);
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var count = TemplateList.SelectedItems.Count;
        NewNoteButton.IsEnabled = count == 1;
        InsertButton.IsEnabled = count == 1;
        RenameButton.IsEnabled = count == 1;
        DeleteButton.IsEnabled = count > 0;
        ExportButton.Content = count > 1 ? $"_Export {count}..." : "_Export...";

        ContentPreview.Text = count == 1 ? SelectedTemplates[0].Content : string.Empty;
    }

    private void TemplateList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void TemplateList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TemplateList.SelectedItems.Count == 1) Finish(TemplateAction.NewNote);
    }

    private void NewNote_Click(object sender, RoutedEventArgs e) => Finish(TemplateAction.NewNote);

    private void Insert_Click(object sender, RoutedEventArgs e) => Finish(TemplateAction.InsertAtCursor);

    private void Finish(TemplateAction action)
    {
        if (SelectedTemplates is not [var template]) return;

        ChosenTemplate = template;
        Action = action;
        DialogResult = true;
    }

    private void SaveCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentContent.Trim().Length == 0)
        {
            MessageBox.Show(this, "The editor is empty - write the template as a note first, then save it from here.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var name = SaveAsTemplate(this, _repository, _machineName, _currentTitle, _currentContent);
        if (name is not null) Reload(name);
    }

    /// <summary>
    /// Asks for a name and saves <paramref name="content"/> as a template,
    /// offering to replace one of the same name. Returns the saved name, or null.
    /// Shared with the main window's File -> Save as template.
    /// </summary>
    public static string? SaveAsTemplate(Window owner, NoteRepository repository, string machine, string suggestedName, string content)
    {
        var name = TextPromptDialog.Show(owner, "Save as template",
            "Template name:\n\nThe editor's markdown is saved as written - placeholders like {{date}} are filled in when the template is used.",
            suggestedName.Trim(), NoteRepository.MaxTemplateNameLength);
        if (name is null) return null;

        try
        {
            if (repository.SaveTemplate(name, content, machine, replace: false) != TemplateSaveResult.NameTaken)
                return name;

            var answer = MessageBox.Show(owner, $"There is already a template called \"{name}\". Replace it?",
                "DevNotes", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return null;

            repository.SaveTemplate(name, content, machine, replace: true);
            return name;
        }
        catch (Exception ex)
        {
            Log.Error("Could not save the template", ex);
            MessageBox.Show(owner, $"Could not save the template.\n\n{ex.Message}", "DevNotes",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTemplates is not [var template]) return;

        var name = TextPromptDialog.Show(this, "Rename template", $"New name for \"{template.Name}\":",
            template.Name, NoteRepository.MaxTemplateNameLength);
        if (name is null || name == template.Name) return;

        try
        {
            if (!_repository.RenameTemplate(template.TemplateId, name, _machineName))
            {
                MessageBox.Show(this, $"There is already a template called \"{name}\".", "DevNotes",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            Reload(name);
        }
        catch (Exception ex)
        {
            ShowError("Could not rename the template", ex);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedTemplates;
        if (selected.Count == 0) return;

        var what = selected.Count == 1 ? $"the template \"{selected[0].Name}\"" : $"{selected.Count} templates";
        var answer = MessageBox.Show(this,
            $"Delete {what}?\n\nThis cannot be undone - export first if you might want it back. Notes made from it are not affected.",
            "DevNotes", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        try
        {
            foreach (var template in selected) _repository.DeleteTemplate(template.TemplateId);
        }
        catch (Exception ex)
        {
            ShowError("Could not delete the template", ex);
        }

        Reload(selectName: null);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var templates = SelectedTemplates.Count > 0
            ? SelectedTemplates
            : (TemplateList.ItemsSource as IReadOnlyList<NoteTemplate> ?? Array.Empty<NoteTemplate>());
        if (templates.Count == 0) return;

        var picker = new OpenFolderDialog { Title = "Export templates to..." };
        if (picker.ShowDialog(this) != true) return;

        try
        {
            var directory = MarkdownTransfer.NewExportDirectory(picker.FolderName, "DevNotes templates");
            var count = MarkdownTransfer.ExportTemplates(templates, directory);

            MessageBox.Show(this, $"Exported {count} template(s) to:\n{directory}", "DevNotes",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowError("Export failed", ex);
        }
    }

    /// <summary>Every chosen file becomes a template, whether or not it was exported as one.</summary>
    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Import templates",
            Filter = "Markdown (*.md;*.markdown;*.txt)|*.md;*.markdown;*.txt|All files (*.*)|*.*",
            Multiselect = true
        };
        if (picker.ShowDialog(this) != true) return;

        var summary = new ImportSummary();
        var items = MarkdownTransfer.Read(picker.FileNames.Select(f => new ImportFile(f, Array.Empty<string>())), summary.Failures);
        if (items.Count == 0 && summary.Failures.Count == 0) return;

        try
        {
            var replace = AskReplaceTemplates(this, _repository, items.Select(i => i.Parsed.Name));
            if (replace is null) return;

            MarkdownTransfer.Import(_repository, _machineName, items, allAsTemplates: true,
                Array.Empty<string>(), replace.Value, summary);
        }
        catch (Exception ex)
        {
            ShowError("Import failed", ex);
        }

        Reload(items.FirstOrDefault()?.Parsed.Name);
        MessageBox.Show(this, summary.Describe(), "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// If any of <paramref name="names"/> already exist, asks once whether to
    /// replace them. True = replace, false = keep the existing ones, null =
    /// cancel the import. True straight away when there is no clash.
    /// </summary>
    public static bool? AskReplaceTemplates(Window owner, NoteRepository repository, IEnumerable<string> names)
    {
        var existing = repository.ListTemplates().Select(t => t.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var clashes = names.Select(n => n.Trim()).Where(existing.Contains).Distinct().ToList();
        if (clashes.Count == 0) return true;

        var list = string.Join("\n", clashes.Take(8).Select(c => "  • " + c)) + (clashes.Count > 8 ? "\n  ..." : string.Empty);
        var answer = MessageBox.Show(owner,
            $"{clashes.Count} template(s) already exist in this database:\n\n{list}\n\n" +
            "Yes: replace them with the imported versions.\nNo: keep the existing ones and skip those files.\nCancel: import nothing.",
            "DevNotes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        return answer switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null
        };
    }

    private void ShowError(string what, Exception ex)
    {
        Log.Error(what, ex);
        MessageBox.Show(this, $"{what}.\n\n{ex.Message}\n\nDetails were written to:\n{Log.CurrentLogPath}",
            "DevNotes", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
