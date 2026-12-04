using System.IO;
using System.Windows;
using System.Windows.Threading;
using DevNotes.Config;
using DevNotes.Data;
using DevNotes.Diagnostics;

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

    /// <summary>
    /// False until the main window is up. Before then there is no window to own
    /// an error message (and no note text to reassure the user about).
    /// </summary>
    private bool _startupComplete;

    /// <summary>
    /// The live database, or null when DevNotes is running as a standalone
    /// editor - no saved connection, or the user chose to work without one when
    /// the server could not be reached.
    /// </summary>
    public NoteRepository? Repository { get; private set; }

    public bool IsConnected => Repository is not null;

    /// <summary>
    /// The file DevNotes was started with (double-clicked, "Open with", or
    /// dropped on the exe), or null. It opens as an unsaved note.
    /// </summary>
    public string? StartupFile { get; private set; }

    /// <summary>What the app is connected to - shown in the status bar.</summary>
    public ConnectionProfile? ActiveProfile => _book.Active;

    private void App_Startup(object sender, StartupEventArgs e)
    {
        Log.StartSession();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Nothing may end the app until the main window exists. Under the
        // default (OnLastWindowClose) the first-run ConnectionDialog - or the
        // connection manager offered after a failed start - counts as the last
        // window, so closing it queues a shutdown that takes the main window
        // down the moment it appears. Switched to OnMainWindowClose below.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        try
        {
            StartupFile = FindStartupFile(e.Args);

            // Already open? Give it the file and go - before connecting to
            // anything, so a double-click is instant.
            if (StartupFile is not null && SingleInstance.TryHandOff(StartupFile))
            {
                Log.Info("Handed the file to the running DevNotes - exiting");
                Shutdown();
                return;
            }

            StartUp();
        }
        catch (Exception ex)
        {
            // Without this, a startup failure reached OnDispatcherUnhandledException,
            // which marked it handled - and with ShutdownMode still
            // OnExplicitShutdown that left a process with no window that could
            // only be ended from Task Manager.
            Log.Error("Startup failed", ex);
            ShowMessage(null,
                "DevNotes could not start.\n\n" + ex.Message + LogHint(),
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// The first command-line argument that names an existing file. A missing
    /// file is reported and ignored - a bad argument must not stop the app.
    /// </summary>
    private static string? FindStartupFile(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            var candidate = arg.Trim().Trim('"');
            if (candidate.Length == 0 || candidate.StartsWith('-')) continue;

            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full))
                {
                    Log.Info($"Started with file {full}");
                    return full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a usable path - reported below.
            }

            Log.Warn($"Ignoring command-line argument \"{arg}\" - no such file");
            ShowMessage(null, $"DevNotes could not find the file:\n\n{arg}", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return null;
    }

    private void StartUp()
    {
        _book = ConnectionStore.Load();
        Log.Info($"Loaded {_book.Profiles.Count} saved connection(s); active: {_book.Active?.Describe() ?? "(none)"}");

        // First run, or the stored file could not be read: create the first
        // profile through the same editor the manager uses. Not when a file was
        // double-clicked - then the user wants the file, not a setup dialog, and
        // DevNotes opens as a plain editor (File -> Connections later).
        if (_book.Active is null && StartupFile is null)
        {
            Log.Info("No usable active connection - showing the connection dialog");

            var editor = new ConnectionDialog();
            if (editor.ShowDialog() == true && editor.Profile is not null)
            {
                _book.Profiles.Add(editor.Profile);
                _book.ActiveId = editor.Profile.Id;
                _book.Normalise();

                // Encrypted at rest with DPAPI (CurrentUser scope) - never plaintext,
                // never in app.config, never in source control.
                ConnectionStore.Save(_book);
            }
            else
            {
                Log.Info("Connection dialog cancelled - starting without a database");
            }
        }

        // No connection is not fatal: DevNotes then runs as a standalone
        // markdown editor, and File -> Connections can connect later.
        if (_book.Active is null)
            Log.Info("No connection - running as a standalone editor");
        else if (!Activate(_book.Active, owner: null))
            Log.Info("No connection could be activated - running as a standalone editor");

        // Set explicitly: WPF makes the first Window ever created the
        // MainWindow, which on first run is the ConnectionDialog.
        var main = new MainWindow();
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();

        // From now on, double-clicked files come to this window.
        SingleInstance.Listen(path => Dispatcher.BeginInvoke(() => main.OpenHandedOffFile(path)));

        _startupComplete = true;
        Log.Info("Startup complete");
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
            // Describe() only - the connection string carries the password and
            // the log is plain text.
            Log.Info($"Activating \"{profile.Name}\" ({profile.Describe()})");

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

                Log.Info($"Connected to {profile.Describe()}");
                return true;
            }
            catch (Exception ex)
            {
                // Includes the "the login cannot create the schema" case, which
                // container testing cannot catch: there sa is sysadmin, so DDL
                // always succeeds.
                Log.Error($"Could not activate \"{profile.Name}\" ({profile.Describe()})", ex);

                profile.LastError = ex.Message;
                TrySaveBook();

                // At startup there is no owner yet. MessageBox.Show(Window, ...)
                // throws "Value cannot be null (Parameter 'window')" for a null
                // owner, so ShowMessage picks the right overload.
                // Cancel never closes the app: at startup it opens DevNotes as a
                // standalone editor; later it leaves things as they were.
                var cancelMeans = owner is null || !IsConnected
                    ? "work without a database (you can still open and save .md files)"
                    : "keep the current connection";

                var answer = ShowMessage(
                    owner,
                    $"DevNotes could not use \"{profile.Name}\" ({profile.Describe()}).\n\n" +
                    ex.Message +
                    $"\n\nYes: try again.\nNo: open the connection manager.\nCancel: {cancelMeans}.",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (answer == MessageBoxResult.Cancel) return false;

                if (answer == MessageBoxResult.No)
                {
                    // Owner is a dependency property, so assigning null is fine -
                    // it is only MessageBox that rejects a null window.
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

    /// <summary>
    /// Saving the book inside the failure path must not raise a second
    /// exception that hides the first - a read-only profile folder would
    /// otherwise replace the real SQL error with an IO one.
    /// </summary>
    private void TrySaveBook()
    {
        try
        {
            ConnectionStore.Save(_book);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not save the connection book", ex);
        }
    }

    /// <summary>
    /// <see cref="MessageBox.Show(Window, string, string, MessageBoxButton, MessageBoxImage)"/>
    /// throws <see cref="ArgumentNullException"/> when the owner is null, so
    /// the ownerless overload is used when there is no window to own it.
    /// </summary>
    private static MessageBoxResult ShowMessage(
        Window? owner, string text, MessageBoxButton buttons, MessageBoxImage image) =>
        owner is null
            ? MessageBox.Show(text, "DevNotes", buttons, image)
            : MessageBox.Show(owner, text, "DevNotes", buttons, image);

    private static string LogHint() => $"\n\nDetails were written to:\n{Log.CurrentLogPath}";

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(_startupComplete ? "Unhandled UI exception" : "Unhandled UI exception during startup", e.Exception);

        try
        {
            // Before startup completes this can only come from a dialog running
            // its own loop (the first-run ConnectionDialog, say) - that dialog
            // stays open, so carrying on is right. A failure that escapes
            // App_Startup itself is caught there and ends the app instead.
            if (_startupComplete)
            {
                ShowMessage(MainWindow,
                    "DevNotes hit an unexpected error. Your unsaved note text is still in the editor.\n\n" +
                    e.Exception.Message + LogHint(),
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                ShowMessage(null,
                    "DevNotes hit an unexpected error while starting.\n\n" + e.Exception.Message + LogHint(),
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception reportFailure)
        {
            Log.Error("Could not report an unhandled exception", reportFailure);
        }

        e.Handled = true;
    }

    /// <summary>Non-UI threads. The runtime ends the process afterwards; this just records why.</summary>
    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        Log.Error($"Unhandled exception on a background thread (terminating: {e.IsTerminating})",
            e.ExceptionObject as Exception);

    /// <summary>A faulted fire-and-forget task nobody awaited, e.g. a preview render.</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error("Unobserved task exception", e.Exception);
        e.SetObserved();
    }
}