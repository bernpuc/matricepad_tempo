using System.Text.Json;
using MatricePadApp;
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

var builder = Host.CreateApplicationBuilder(args);

// appsettings.json ships with the installer and is overwritten on every
// upgrade (see Installer.nsi) so new default keys always reach existing
// installs. Anything a user needs to override locally (e.g. a manually set
// ComPort) goes in this optional, installer-untouched file instead, layered
// on top so only the keys actually present in it take effect.
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);

builder.Services.Configure<MatricePadOptions>(builder.Configuration.GetSection(MatricePadOptions.SectionName));

builder.Services.AddSingleton<IAudioStateProvider, AudioStateProvider>();
builder.Services.AddSingleton<ISerialManager, SerialManager>();
builder.Services.AddSingleton<MediaInfoProvider>();
builder.Services.AddSingleton<IMediaInfoProvider>(sp => sp.GetRequiredService<MediaInfoProvider>());
builder.Services.AddSingleton<AudioCaptureProvider>();
builder.Services.AddSingleton<IAudioCaptureProvider>(sp => sp.GetRequiredService<AudioCaptureProvider>());
builder.Services.AddHostedService<Worker>();

var logDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MatricePad", "logs");
builder.Logging.AddProvider(new FileLoggerProvider(logDirectory));

var host = builder.Build();
host.Run();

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
