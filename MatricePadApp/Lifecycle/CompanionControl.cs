using System.Diagnostics;
using MatricePadApp.Logging;
using MatricePadApp.Native;

namespace MatricePadApp.Lifecycle;

/// <summary>
/// The user-facing off switch. The scheduled task relaunches the companion
/// every 5 minutes (self-healing), so "End task" in Task Manager no longer
/// stops it -- these Start-menu commands do:
/// <list type="bullet">
/// <item><c>--stop</c>: writes a per-user "stopped" marker, asks the running
/// instance to shut down cleanly (named event), and confirms with a dialog.
/// While the marker exists every launch -- logon, the 5-minute repeat, the
/// Firmware Updater's restart -- exits immediately.</item>
/// <item><c>--start</c>: removes the marker and launches the companion.</item>
/// </list>
/// Add <c>--quiet</c> to either to skip the confirmation dialog (scripts, tests).
/// The marker lives in %APPDATA%, so neither command needs admin rights (the
/// scheduled task itself can't be disabled by a standard user).
/// </summary>
public static class CompanionControl
{
    public const string StopEventName = @"Local\MatricePadApp.Companion.Stop";
    private const string ProductName = "Matrice Pad Tempo Companion";
    private static readonly TimeSpan StopWaitTimeout = TimeSpan.FromSeconds(15);

    public static string StopMarkerPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MatricePad", "stopped");

    public static bool IsStoppedByUser => File.Exists(StopMarkerPath);

    private static bool _quiet;

    /// <summary>Handles --stop / --start. Returns true if args were a control command.</summary>
    public static bool TryHandleCommand(string[] args, FileLoggerProvider log)
    {
        if (args.Length == 0)
        {
            return false;
        }

        _quiet = args.Contains("--quiet");
        switch (args[0])
        {
            case "--stop":
                Stop(log);
                return true;
            case "--start":
                Start(log);
                return true;
            default:
                return false;
        }
    }

    private static void Stop(FileLoggerProvider log)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StopMarkerPath)!); // non-null: StopMarkerPath is always a full path under %APPDATA%
        File.WriteAllText(StopMarkerPath, $"Stopped by the user at {DateTime.Now:yyyy-MM-dd HH:mm:ss} via the Start menu.{Environment.NewLine}");
        log.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Information] MatricePadApp: Stopped by the user (Start menu); scheduled launches will exit until \"Start\" is chosen");

        if (EventWaitHandle.TryOpenExisting(StopEventName, out var stopEvent))
        {
            using (stopEvent)
            {
                stopEvent.Set();
            }
        }

        if (!WaitForOtherInstancesToExit(StopWaitTimeout))
        {
            // Graceful shutdown didn't finish (e.g. a hung instance) -- the
            // marker already prevents relaunch, so ending it is safe.
            foreach (var p in OtherInstances())
            {
                using (p)
                {
                    try
                    {
                        p.Kill();
                    }
                    catch
                    {
                        // Already gone, or not ours to kill.
                    }
                }
            }
        }

        ShowMessage(
            $"{ProductName} is stopped.\n\n" +
            "It won't start again -- not even after you sign out or restart -- until you choose " +
            $"\"Start {ProductName}\" from the Start menu.",
            MessageBoxIcon.Information);
    }

    private static void Start(FileLoggerProvider log)
    {
        try
        {
            File.Delete(StopMarkerPath);
        }
        catch (IOException)
        {
            // Not there -- fine.
        }

        if (OtherInstances().Any(p => { using (p) { return true; } }))
        {
            ShowMessage($"{ProductName} is already running.", MessageBoxIcon.Information);
            return;
        }

        log.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Information] MatricePadApp: Started by the user (Start menu)");
        var exe = Environment.ProcessPath;
        if (exe is not null)
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose();
        }

        ShowMessage(
            $"{ProductName} is running again. It will also start automatically every time you sign in.",
            MessageBoxIcon.Information);
    }

    private static bool WaitForOtherInstancesToExit(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var others = OtherInstances();
            var anyLeft = others.Count > 0;
            foreach (var p in others)
            {
                p.Dispose();
            }

            if (!anyLeft)
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return false;
    }

    // Same user session only: Process.GetProcessesByName sees other users'
    // processes too, but we must never touch those.
    private static List<Process> OtherInstances()
    {
        using var self = Process.GetCurrentProcess();
        var result = new List<Process>();
        foreach (var p in Process.GetProcessesByName(self.ProcessName))
        {
            if (p.Id != self.Id && p.SessionId == self.SessionId)
            {
                result.Add(p);
            }
            else
            {
                p.Dispose();
            }
        }

        return result;
    }

    private enum MessageBoxIcon : uint
    {
        Information = 0x40,
    }

    private static void ShowMessage(string text, MessageBoxIcon icon)
    {
        if (!_quiet)
        {
            Win32.MessageBox(0, text, ProductName, (uint)icon);
        }
    }
}
