using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DevNotes.Config;

namespace DevNotes;

/// <summary>
/// Editor for one saved connection - used for the first-run profile and for
/// New/Edit in the connection manager.
///
/// The connection is tested before the dialog closes: filling in a form, being
/// told it worked, and only discovering on the next screen that the password was
/// wrong is a needless round trip.
/// SQL authentication only - there is no integrated-security path to fall back
/// on, by design.
/// </summary>
public partial class ConnectionDialog : Window
{
    /// <summary>The edited profile. Only set once the form validated and tested.</summary>
    public ConnectionProfile? Profile { get; private set; }

    private readonly string? _existingId;
    private readonly DateTime? _existingLastUsedUtc;

    public ConnectionDialog() : this(null)
    {
    }

    public ConnectionDialog(ConnectionProfile? existing)
    {
        InitializeComponent();

        _existingId = existing?.Id;
        _existingLastUsedUtc = existing?.LastUsedUtc;

        NameBox.Text = existing?.Name ?? "Local test";
        ServerBox.Text = existing?.Server ?? "localhost,1433";
        DatabaseBox.Text = existing?.Database ?? "DevNotes";
        UserBox.Text = existing?.UserId ?? "sa";
        PasswordBox.Password = existing?.Password ?? string.Empty;

        Title = existing is null
            ? "DevNotes - new connection"
            : "DevNotes - edit connection";
    }

    /// <summary>
    /// Builds the profile from the form. Editing keeps the original id and
    /// "last used" stamp, but drops the previous test result: it described the
    /// details as they were before this edit.
    /// </summary>
    private ConnectionProfile BuildProfile() => new()
    {
        Id = _existingId ?? ConnectionProfile.NewId(),
        LastUsedUtc = _existingLastUsedUtc,
        Name = NameBox.Text.Trim(),
        Server = ServerBox.Text.Trim(),
        Database = DatabaseBox.Text.Trim(),
        UserId = UserBox.Text.Trim(),
        Password = PasswordBox.Password
    };

    private void Test_Click(object sender, RoutedEventArgs e)
    {
        var candidate = BuildProfile();
        if (!Validate(candidate, out var problem))
        {
            ShowMessage(problem, isError: true);
            return;
        }

        if (ConnectionProfile.TryTest(candidate, out var message))
            ShowMessage(message, isError: false);
        else
            ShowMessage(message, isError: true);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var candidate = BuildProfile();

        if (!Validate(candidate, out var problem))
        {
            ShowMessage(problem, isError: true);
            return;
        }

        Cursor previous = Cursor;
        Cursor = Cursors.Wait;
        bool tested;
        string message;
        try
        {
            tested = ConnectionProfile.TryTest(candidate, out message);
            if (tested) candidate.LastTestOkUtc = DateTime.UtcNow;
            else candidate.LastError = message;
        }
        finally
        {
            Cursor = previous;
        }

        if (!tested)
        {
            ShowMessage(message, isError: true);
            return;
        }

        candidate.Normalise();
        Profile = candidate;
        DialogResult = true;
    }

    private static bool Validate(ConnectionProfile candidate, out string problem)
    {
        if (string.IsNullOrWhiteSpace(candidate.Server)
            || string.IsNullOrWhiteSpace(candidate.Database)
            || string.IsNullOrWhiteSpace(candidate.UserId))
        {
            problem = "Server, database and SQL login are all required.";
            return false;
        }

        if (!candidate.HasPassword)
        {
            problem = "A password is required for SQL authentication.";
            return false;
        }

        problem = string.Empty;
        return true;
    }

    private void ShowMessage(string message, bool isError)
    {
        MessageText.Text = message;
        MessageText.Foreground = (Brush)FindResource(isError ? "ErrorBrush" : "SuccessBrush");
    }
}