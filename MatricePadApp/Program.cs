using System.Text.Json;
using MatricePadApp;
using MatricePadApp.Diagnostics;
using MatricePadApp.Lifecycle;
using MatricePadApp.Logging;
using MatricePadApp.Services;
using MatricePadApp.Services.Interfaces;

// Invoked by Installer.nsi only, synchronously, during the elevated install
// itself -- never on a normal launch. MatricePadApp otherwise always runs
// unelevated (least-privilege, per docs/spec-installer.md §7) and can't
// write into $INSTDIR (standard Program Files ACLs deny Users write access);
// running this from the elevated installer process is the only place it can
// actually succeed.
if (args.Length > 0 && args[0] == "--migrate-appsettings")
{
    MigrateLegacyComPortOverride();
    return;
}

var logDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MatricePad", "logs");
var fileLoggerProvider = new FileLoggerProvider(logDirectory);

// Last-chance crash record. Without this an unhandled exception on any
// background thread kills the process with nothing in our own log -- the
// scheduled task's 5-minute repeat brings it back, but we'd never know why.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    fileLoggerProvider.Write(
        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Critical] MatricePadApp: Unhandled exception, process terminating{Environment.NewLine}{e.ExceptionObject}");

// Start-menu "Stop"/"Start" commands (see CompanionControl). Then, while the
// user has stopped the companion, every launch -- at logon, the task's
// 5-minute repeat, the Firmware Updater's restart -- exits right here.
if (CompanionControl.TryHandleCommand(args, fileLoggerProvider))
{
    return;
}

if (CompanionControl.IsStoppedByUser)
{
    return;
}

// Single instance per user session. The scheduled task already uses
// MultipleInstances=IgnoreNew, but a manual launch (double-click, dotnet run)
// alongside it would otherwise fight it for the COM port.
using var singleInstance = new Mutex(initiallyOwned: false, @"Local\MatricePadApp.Companion");
try
{
    if (!singleInstance.WaitOne(TimeSpan.Zero))
    {
        fileLoggerProvider.Write(
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Information] MatricePadApp: Another instance is already running; exiting");
        return;
    }
}
catch (AbandonedMutexException)
{
    // Previous instance was killed (taskkill /F by the installer or Firmware
    // Updater) without releasing it -- we now own it, carry on.
}

// Content root pinned to the exe's own folder. The default is the *current
// directory*, so launching from anywhere else (a shortcut with a different
// "Start in", a command prompt, a script) silently loaded no appsettings.json
// at all -- empty ArduinoVidPidList, so the board was never found. Scheduled-
// task launches only worked by luck: .NET special-cases a System32 cwd.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// The default builder adds Console, Debug, EventSource and (on Windows)
// EventLog providers. EventLog was copying every warning into the Windows
// Application log -- thousands of entries a day while the board was
// unplugged -- and there's no console (WinExe). Our own file log is the
// one place diagnostics go.
builder.Logging.ClearProviders();
builder.Logging.AddProvider(fileLoggerProvider);

// appsettings.json ships with the installer and is overwritten on every
// upgrade (see Installer.nsi) so new default keys always reach existing
// installs. Anything a user needs to override locally (e.g. a manually set
// ComPort) goes in this optional, installer-untouched file instead, layered
// on top so only the keys actually present in it take effect.
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);

builder.Services.Configure<MatricePadOptions>(builder.Configuration.GetSection(MatricePadOptions.SectionName));

builder.Services.AddSingleton<IAudioDeviceWatcher, AudioDeviceWatcher>();
builder.Services.AddSingleton<IAudioStateProvider, AudioStateProvider>();
builder.Services.AddSingleton<ISerialManager, SerialManager>();
builder.Services.AddSingleton<MediaInfoProvider>();
builder.Services.AddSingleton<IMediaInfoProvider>(sp => sp.GetRequiredService<MediaInfoProvider>());
builder.Services.AddSingleton<AudioCaptureProvider>();
builder.Services.AddSingleton<IAudioCaptureProvider>(sp => sp.GetRequiredService<AudioCaptureProvider>());
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<DiagnosticsMonitor>();

var host = builder.Build();

// "Stop" from the Start menu signals this event for a clean shutdown (port
// closed, capture disposed) instead of killing the process.
using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, CompanionControl.StopEventName);
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
var stopRegistration = ThreadPool.RegisterWaitForSingleObject(
    stopEvent,
    (_, _) =>
    {
        host.Services.GetRequiredService<ILogger<CompanionControlLog>>().LogInformation("Stop requested from the Start menu; shutting down");
        lifetime.StopApplication();
    },
    null,
    Timeout.Infinite,
    executeOnlyOnce: true);

host.Run();
stopRegistration.Unregister(null);

// Installer.nsi backs up the pre-upgrade appsettings.json to
// appsettings.upgrade-backup.json before overwriting it, rather than copying
// the whole file straight into appsettings.local.json: .NET's config system
// merges JSON arrays across providers by index instead of replacing them, so
// a stale full-file copy would silently keep pinning old array elements
// (e.g. VoiceCallProcessNames) forever, even after appsettings.json's
// shipped defaults change. This pulls forward only the one field actually
// meant to be user-overridable -- ComPort -- into a fresh, minimal
// appsettings.local.json, then discards the backup either way.
static void MigrateLegacyComPortOverride()
{
    var backupPath = Path.Combine(AppContext.BaseDirectory, "appsettings.upgrade-backup.json");
    if (!File.Exists(backupPath))
    {
        return;
    }

    try
    {
        var localPath = Path.Combine(AppContext.BaseDirectory, "appsettings.local.json");
        if (!File.Exists(localPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(backupPath));
            if (doc.RootElement.TryGetProperty("MatricePad", out var matricePad) &&
                matricePad.TryGetProperty("ComPort", out var comPort) &&
                comPort.ValueKind == JsonValueKind.String)
            {
                var localOverride = new { MatricePad = new { ComPort = comPort.GetString() } };
                File.WriteAllText(localPath, JsonSerializer.Serialize(localOverride, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }
    catch
    {
        // Best-effort: a malformed/unreadable backup just means the ComPort
        // override isn't carried forward this once -- not worth failing startup.
    }

    try
    {
        File.Delete(backupPath);
    }
    catch
    {
        // Leftover backup file is harmless clutter, not worth failing startup over.
    }
}

// Log category for the Stop-request line above (top-level statements can't
// supply a type of their own).
internal sealed class CompanionControlLog;
