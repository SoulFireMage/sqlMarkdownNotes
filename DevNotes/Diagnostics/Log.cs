using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace DevNotes.Diagnostics;

/// <summary>
/// Plain-text diagnostic log: one file per day under
/// <c>%LOCALAPPDATA%\DevNotes\Logs</c>, kept for <see cref="RetentionDays"/> days.
///
/// Deliberately tiny and dependency-free. Two rules:
/// <list type="bullet">
/// <item>It never throws. A logging failure must never become the error the
/// user sees - least of all during startup.</item>
/// <item>It is plain text, so it must never be handed a connection string or a
/// password. Identify a target with <c>ConnectionProfile.Describe()</c>.</item>
/// </list>
/// </summary>
public static class Log
{
    private const int RetentionDays = 14;

    private static readonly object Gate = new();

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Folder holding the log files - quoted in the error dialogs so the user can find it.</summary>
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DevNotes", "Logs");

    /// <summary>Today's log file.</summary>
    public static string CurrentLogPath =>
        Path.Combine(LogDirectory, $"devnotes-{DateTime.Now:yyyyMMdd}.log");

    public static void Info(string message) => Write("INFO ", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN ", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    /// <summary>Writes the session header and removes logs past the retention period.</summary>
    public static void StartSession()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

        Info($"---- DevNotes {version} starting on {Environment.MachineName} " +
             $"(.NET {Environment.Version}, {RuntimeInformation.OSDescription}) ----");

        PruneOldLogs();
    }

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            var entry = new StringBuilder()
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(' ').Append(level)
                .Append(" [").Append(Environment.CurrentManagedThreadId).Append("] ")
                .Append(message);

            // ToString, not Message: type, stack trace and inner exceptions are
            // what make a log entry diagnosable after the fact.
            if (ex is not null)
                entry.AppendLine().Append(ex);

            entry.AppendLine();

            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);

                // FileShare.ReadWrite: the log can be open in an editor, or a
                // second instance can be writing, without either failing.
                using var stream = new FileStream(
                    CurrentLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, Utf8NoBom);
                writer.Write(entry.ToString());
            }
        }
        catch (Exception)
        {
            // Nowhere left to report it - and it must not take the app down.
        }
    }

    private static void PruneOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogDirectory)) return;

            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "devnotes-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception)
        {
            // Housekeeping only.
        }
    }
}
