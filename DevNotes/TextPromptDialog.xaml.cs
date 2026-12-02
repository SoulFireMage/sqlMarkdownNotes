using System.Windows;

namespace DevNotes;

/// <summary>A one-line text prompt - folder names, for now.</summary>
public partial class TextPromptDialog : Window
{
    private TextPromptDialog(string title, string prompt, string initialText, int maxLength)
    {
        InitializeComponent();

        Title = title;
        PromptText.Text = prompt;
        InputBox.MaxLength = maxLength;
        InputBox.Text = initialText;
        InputBox.SelectAll();
    }

    /// <summary>Shows the prompt modally. Returns the trimmed text, or null if cancelled or left empty.</summary>
    public static string? Show(Window owner, string title, string prompt, string initialText = "", int maxLength = 100)
    {
        var dialog = new TextPromptDialog(title, prompt, initialText, maxLength) { Owner = owner };
        if (dialog.ShowDialog() != true) return null;

        var text = dialog.InputBox.Text.Trim();
        return text.Length == 0 ? null : text;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
