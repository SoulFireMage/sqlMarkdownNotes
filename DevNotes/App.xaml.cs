using System.Windows;
using System.Windows.Threading;
using DevNotes.Config;
using DevNotes.Data;

namespace DevNotes;

/// <summary>
/// Owns the connection lifecycle: load the saved profiles, create the first one
/// if there are none, make one live (schema bootstrap, then a repository), and
/// apply a switch when the connection manager asks for one.
/// </summary>
public partial class App : Application
{
    private ConnectionBook _book = new();

    /// <summary>The connection string currently in use; null before the first activation.</summary>
    private string? _activeConnectionString;

    /// <summary>Ready to use once startup has completed.</summary>
    public NoteRepository Repository { get; private set; } = null!;

    /// <summary>What the app is connected to - shown in the status bar.</summary>
    public ConnectionProfile? ActiveProfile => _book.Active;

    private void App_Startup(object sender, StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Nothing may end the app until the main window exists. Under the
        // default (OnLastWindowClose) the first-run ConnectionDialog - or the
        // connection manager offered after a failed start - counts as the last
        // window, so closing it queues a shutdown that takes the main window
        // down the moment it appears. Switched to OnMainWindowClose below.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _book = ConnectionStore.Load();

        // First run, or the stored file could not be read: create the first
        // profile through the same editor the manager uses.
        if (_book.Active is null)
        {
            var editor = new ConnectionDialog();
            if (editor.ShowDialog() != true || editor.Profile is null)
            {
                Shutdown();
                return;
            }

            _book.Profiles.Add(editor.Profile);
            _book.ActiveId = editor.Profile.Id;
            _book.Normalise();

            // Encrypted at rest with DPAPI (CurrentUser scope) - never plaintext,
            // never in app.config, never in source control.
            ConnectionStore.Save(_book);
        }

        if (!Activate(_book.Active!, owner: null))
        {
            Shutdown();
            return;
        }

        // Set explicitly: WPF makes the first Window ever created the
        // MainWindow, which on first run is the ConnectionDialog.
        var main = new MainWindow();
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }

    /// <summary>
    /// File -> Connections. Returns true only when the live connection actually
    /// changed, in which case the caller must reload everything that came from
    /// the database.
    /// </summary>
    public bool ManageConnections(Window owner)
    {
        var manager = new ConnectionManagerDialog(_book) { Owner = owner };
        manager.ShowDialog();

        // Honour a requested switch; otherwise re-check the active profile, since
        // editing its details keeps its id but changes the target.
        var target = _book.Find(manager.RequestedActiveId) ?? _book.Active;
        if (target is null) return false;

        if (target.BuildConnectionString() == _activeConnectionString) return false;

        return Activate(target, owner);
    }

    /// <summary>
    /// Makes a profile the live connection. The schema is bootstrapped first and
    /// only then is the repository swapped, so a failure - a wrong password, a
    /// missing database, a login with no DDL rights - is reported and leaves the
    /// previous connection working.
    /// </summary>
    private bool Activate(ConnectionProfile profile, Window? owner)
    {
        while (true)
        {
            var connectionString = profile.BuildConnectionString();

            try
            {
                // Runs on every start and before every switch; the DDL is
                // idempotent and a missing object is repaired without a manual
                // production job.
                Schema.EnsureCreated(connectionString);

                Repository = new NoteRepository(connectionString);
                _activeConnectionString = connectionString;

                _book.ActiveId = profile.Id;
                profile.LastUsedUtc = DateTime.UtcNow;
                profile.LastTestOkUtc = DateTime.UtcNow;
                profile.LastError = null;
                ConnectionStore.Save(_book);

                return true;
            }
            catch (Exception ex)
            {
                // Includes the "the login cannot create the schema" case, which
                // container testing cannot catch: there sa is sysadmin, so DDL
                // always succeeds.
                profile.LastError = ex.Message;
                ConnectionStore.Save(_book);

                var answer = MessageBox.Show(
                    owner,
                    $"DevNotes could not use \"{profile.Name}\" ({profile.Describe()}).\n\n" +
                    ex.Message +
                    "\n\nYes: try again.\nNo: open the connection manager.\nCancel: close DevNotes.",
                    "DevNotes",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (answer == MessageBoxResult.Cancel) return false;

                if (answer == MessageBoxResult.No)
                {
                    var manager = new ConnectionManagerDialog(_book) { Owner = owner };
                    manager.ShowDialog();

                    var requested = _book.Find(manager.RequestedActiveId) ?? _book.Active;
                    if (requested is null) return false;

                    profile = requested;
                }

                // Yes falls through and retries with the same profile.
            }
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            "DevNotes hit an unexpected error. Your unsaved note text is still in the editor.\n\n" +
            e.Exception.Message,
            "DevNotes",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }
}