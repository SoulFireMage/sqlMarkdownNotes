using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevNotes.Config;
using DevNotes.Data;

namespace DevNotes;

/// <summary>
/// The connection manager: every saved profile, which one is active, and the
/// actions on them.
///
/// It never switches the live connection itself. "Use this connection" records
/// the choice and closes; <see cref="App"/> does the schema bootstrap and
/// repository swap afterwards, so a failure can be reported without leaving the
/// app half-switched. Edits are written to the encrypted book as they are made.
/// </summary>
public partial class ConnectionManagerDialog : Window
{
    private readonly ConnectionBook _book;
    private bool _isRefreshing;

    /// <summary>
    /// The profile the user asked to switch to, if any. It is a request only -
    /// <see cref="App"/> applies it, and only once the switch has succeeded.
    /// </summary>
    public string? RequestedActiveId { get; private set; }

    /// <summary>Row shape for the list - carries the active marker.</summary>
    private sealed class ProfileRow
    {
        public required ConnectionProfile Profile { get; init; }
        public required bool IsActive { get; init; }

        public string Marker => IsActive ? "●" : string.Empty;
        public string Title => Profile.Name;
        public string Detail => Profile.Describe();
    }

    public ConnectionManagerDialog(ConnectionBook book)
    {
        InitializeComponent();

        _book = book;
        RefreshList(selectId: book.ActiveId);
    }

    private ConnectionProfile? Selected => (ProfileList.SelectedItem as ProfileRow)?.Profile;

    private void RefreshList(string? selectId)
    {
        _isRefreshing = true;
        try
        {
            var rows = _book.Profiles
                .Select(profile => new ProfileRow
                {
                    Profile = profile,
                    IsActive = profile.Id == _book.ActiveId
                })
                .ToList();

            ProfileList.ItemsSource = rows;
            ProfileList.SelectedItem = rows.FirstOrDefault(r => r.Profile.Id == selectId)
                                       ?? rows.FirstOrDefault();
        }
        finally
        {
            _isRefreshing = false;
        }

        UpdateDetails();
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing) return;

        UpdateDetails();
    }

    private void UpdateDetails()
    {
        var profile = Selected;

        EditButton.IsEnabled = profile is not null;
        DuplicateButton.IsEnabled = profile is not null;
        TestButton.IsEnabled = profile is not null;

        // The connection in use cannot be "used" again, and it cannot be deleted:
        // deleting it would leave the app pointing at nothing.
        UseButton.IsEnabled = profile is not null && profile.Id != _book.ActiveId;
        DeleteButton.IsEnabled = profile is not null
                                 && profile.Id != _book.ActiveId
                                 && _book.Profiles.Count > 1;

        DetailName.Text = profile?.Name ?? "-";
        DetailServer.Text = profile?.Server ?? "-";
        DetailDatabase.Text = profile?.Database ?? "-";
        DetailLogin.Text = profile?.UserId ?? "-";
        DetailPassword.Text = profile is null
            ? "-"
            : profile.HasPassword ? "stored, encrypted" : "(none)";

        DetailHistory.Text = BuildHistory(profile);
        DetailHistory.Foreground = (Brush)FindResource(
            profile?.LastError is null ? "SubtleTextBrush" : "ErrorBrush");
    }

    private static string BuildHistory(ConnectionProfile? profile)
    {
        if (profile is null) return "-";

        var lines = new List<string>();

        if (profile.LastUsedUtc is { } used)
            lines.Add($"Last used {Timestamps.Format(used)}");

        if (profile.LastTestOkUtc is { } tested)
            lines.Add($"Last successful test {Timestamps.Format(tested)}");

        if (profile.LastError is { } error)
            lines.Add($"Last error: {error}");

        if (lines.Count == 0)
            lines.Add("Not used on this machine yet.");

        return string.Join("\n", lines);
    }

    private void ShowResult(string message, bool isError)
    {
        DetailHistory.Text = message;
        DetailHistory.Foreground = (Brush)FindResource(isError ? "ErrorBrush" : "SuccessBrush");
    }

    private void Persist() => ConnectionStore.Save(_book);

    // ---------------------------------------------------------------------
    // Actions
    // ---------------------------------------------------------------------

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var editor = new ConnectionDialog { Owner = this };
        if (editor.ShowDialog() != true || editor.Profile is null) return;

        _book.Profiles.Add(editor.Profile);
        _book.Normalise();
        Persist();

        RefreshList(editor.Profile.Id);
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var profile = Selected;
        if (profile is null) return;

        var editor = new ConnectionDialog(profile) { Owner = this };
        if (editor.ShowDialog() != true || editor.Profile is null) return;

        var index = _book.Profiles.IndexOf(profile);
        if (index >= 0) _book.Profiles[index] = editor.Profile;

        _book.Normalise();
        Persist();

        RefreshList(editor.Profile.Id);
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        var profile = Selected;
        if (profile is null) return;

        var copy = profile.Clone();
        _book.Profiles.Add(copy);
        Persist();

        RefreshList(copy.Id);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var profile = Selected;
        if (profile is null) return;

        if (profile.Id == _book.ActiveId)
        {
            MessageBox.Show(this,
                $"\"{profile.Name}\" is the connection in use. Switch to another one with \"Use this connection\" first.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Delete \"{profile.Name}\"?",
            "DevNotes", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        if (!_book.TryRemove(profile.Id))
        {
            MessageBox.Show(this,
                "The last saved connection cannot be deleted - DevNotes always needs somewhere to connect to.",
                "DevNotes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Persist();
        RefreshList(_book.ActiveId);
    }

    private void Test_Click(object sender, RoutedEventArgs e)
    {
        var profile = Selected;
        if (profile is null) return;

        Cursor previous = Cursor;
        Cursor = Cursors.Wait;
        try
        {
            if (ConnectionProfile.TryTest(profile, out var message))
            {
                profile.LastTestOkUtc = DateTime.UtcNow;
                profile.LastError = null;
                Persist();
                ShowResult(message, isError: false);
            }
            else
            {
                profile.LastError = message;
                Persist();
                ShowResult(message, isError: true);
            }
        }
        finally
        {
            Cursor = previous;
        }
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        var profile = Selected;
        if (profile is null || profile.Id == _book.ActiveId) return;

        // Requested, not recorded: the book's active profile is only changed once
        // the switch has actually succeeded. Otherwise a profile that cannot
        // connect would sit marked active while the app runs on the previous
        // one, and the next start would try the broken one again.
        RequestedActiveId = profile.Id;
        DialogResult = true;
    }
}