using MatricePadApp;
using MatricePadApp.Logging;
using MatricePadApp.Services;
using MatricePadApp.Services.Interfaces;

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
