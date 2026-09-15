using System.Windows;
using DevNotes.Data;

namespace DevNotes;

/// <summary>What the user chose when a save collided with someone else's edit.</summary>
public enum ConflictChoice
{
    /// <summary>Leave the editor exactly as it is; nothing was written.</summary>
    Cancel,

    /// <summary>Discard the local changes and take what is on the server.</summary>
    Reload,

    /// <summary>Replace the server copy with the local one.</summary>
    Overwrite,

    /// <summary>Keep both: write the local text as a new note.</summary>
    SaveAsNew
}

/// <summary>
/// Shown instead of, or alongside, the MessageBox-style confirm when the
/// <c>RowVer</c> compare in the save path finds the row has moved.
///
/// The three actions are deliberately all-lossless-or-explicit: "Save as a new
/// note" is the escape hatch that guarantees nobody ever loses work.
/// </summary>
public partial class ConflictDialog : Window
{
    public ConflictChoice Choice { get; private set; } = ConflictChoice.Cancel;

    private ConflictDialog(string machineName, DateTime editedDateUtc)
    {
        InitializeComponent();

        HeadlineText.Text =
            $"This note was edited on {machineName} at {Timestamps.FormatTime(editedDateUtc)} since you opened it.";

        DetailText.Text =
            "Your unsaved changes are still in the editor. Reloading discards them and takes " +
            "the other machine's version; overwriting replaces that version with yours; saving " +
            "as a new note keeps both.";
    }

    /// <summary>Shows the dialog modally and returns the chosen action.</summary>
    public static ConflictChoice Show(Window owner, string machineName, DateTime editedDateUtc)
    {
        var dialog = new ConflictDialog(machineName, editedDateUtc) { Owner = owner };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Close(ConflictChoice.Reload);

    private void Overwrite_Click(object sender, RoutedEventArgs e) => Close(ConflictChoice.Overwrite);

    private void SaveAsNew_Click(object sender, RoutedEventArgs e) => Close(ConflictChoice.SaveAsNew);

    private void Close(ConflictChoice choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}