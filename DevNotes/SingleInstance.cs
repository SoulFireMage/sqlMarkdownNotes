using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using DevNotes.Diagnostics;

namespace DevNotes;

/// <summary>
/// One window for double-clicked files. A DevNotes launched with a file first
/// offers it to a DevNotes that is already running; if one takes it, the new
/// launch exits before it has connected to anything. Otherwise it starts as
/// normal and becomes the one that takes files from later launches.
///
/// The hand-off is a named pipe restricted to the current user
/// (<see cref="PipeOptions.CurrentUserOnly"/>) and named per Windows session,
/// so another user - or the same user on another remote desktop session - never
/// receives the file. The message is one line: the file's full path. The
/// receiver answers "ok" once it has queued the file.
///
/// A launch without a file always starts its own window (it may be wanted for
/// a different connection).
/// </summary>
public static class SingleInstance
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    internal static string PipeName { get; set; } =
        $"DevNotes.OpenFile.{Environment.UserDomainName}.{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";

    /// <summary>
    /// Offers <paramref name="path"/> to a running DevNotes. True if it took
    /// it - the caller should then exit. False if none is running or it did
    /// not answer, in which case the caller opens the file itself.
    /// </summary>
    public static bool TryHandOff(string path)
    {
        // No listener: answer at once rather than waiting out a connect timeout.
        if (!ListenerExists()) return false;

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            client.Connect((int)ConnectTimeout.TotalMilliseconds);

            // The receiver is not the foreground app; this launch is (the user
            // just double-clicked), so it may pass that right on.
            AllowSetForegroundWindow(AsfwAny);

            var request = Encoding.UTF8.GetBytes(path + "\n");
            client.Write(request, 0, request.Length);
            client.Flush();

            using var reader = new StreamReader(client, Encoding.UTF8, false, 256, leaveOpen: true);
            var reply = reader.ReadLineAsync();
            if (!reply.Wait(ReplyTimeout))
            {
                Log.Warn("The running DevNotes did not answer the file hand-off - opening here instead");
                return false;
            }

            return reply.Result == "ok";
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or AggregateException)
        {
            Log.Warn("Could not hand the file to the running DevNotes - opening here instead", ex);
            return false;
        }
    }

    /// <summary>
    /// Lists the pipe namespace rather than probing the pipe itself: opening
    /// (or even File.Exists on) a pipe path connects to it, which would use up
    /// the listener's only instance.
    /// </summary>
    private static bool ListenerExists()
    {
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\")
                .Any(p => string.Equals(Path.GetFileName(p), PipeName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Log.Warn("Could not list named pipes - assuming no DevNotes is running", ex);
            return false;
        }
    }

    /// <summary>
    /// Starts taking files from later launches. <paramref name="onFile"/> is
    /// called on a background thread. If another DevNotes already holds the
    /// pipe, this one keeps trying quietly and takes over when that one closes.
    /// </summary>
    public static void Listen(Action<string> onFile)
    {
        var thread = new Thread(() => ListenLoop(onFile))
        {
            IsBackground = true,
            Name = "DevNotes file hand-off"
        };
        thread.Start();
    }

    private static void ListenLoop(Action<string> onFile)
    {
        while (true)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            }
            catch (IOException)
            {
                // Another DevNotes window is the receiver.
                Thread.Sleep(3000);
                continue;
            }
            catch (Exception ex)
            {
                Log.Warn("File hand-off listener could not start", ex);
                return;
            }

            using (server)
            {
                try
                {
                    server.WaitForConnection();

                    using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                    var line = reader.ReadLineAsync();
                    if (!line.Wait(ReplyTimeout)) continue;

                    var path = line.Result?.Trim();
                    var accepted = !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && File.Exists(path);
                    if (accepted)
                    {
                        Log.Info($"File handed over by another launch: {path}");
                        onFile(path!);
                    }

                    var reply = Encoding.UTF8.GetBytes(accepted ? "ok\n" : "no\n");
                    server.Write(reply, 0, reply.Length);
                    server.Flush();
                    server.WaitForPipeDrain();
                }
                catch (Exception ex)
                {
                    Log.Warn("File hand-off failed", ex);
                }
            }
        }
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
