using MatricePadApp.Services.Interfaces;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MatricePadApp.Services;

/// <summary>
/// Registers for Core Audio endpoint notifications and bumps
/// <see cref="Generation"/> whenever a render endpoint changes in a way that
/// can invalidate an MMDevice/WASAPI client someone is holding. Callbacks
/// arrive on a Core Audio worker thread and must return quickly without
/// calling back into Core Audio, so this only increments a counter -- the
/// consumers do the actual re-acquisition on their own threads.
/// </summary>
public sealed class AudioDeviceWatcher : IAudioDeviceWatcher, IMMNotificationClient, IDisposable
{
    private readonly ILogger<AudioDeviceWatcher> _logger;
    private readonly MMDeviceEnumerator? _enumerator;
    private int _generation;

    public int Generation => Volatile.Read(ref _generation);

    public AudioDeviceWatcher(ILogger<AudioDeviceWatcher> logger)
    {
        _logger = logger;
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch (Exception ex)
        {
            // Without notifications the providers still recover on their own
            // read/capture errors, just not on a silent default-device switch.
            _logger.LogWarning(ex, "Could not register for audio device notifications");
        }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            Bump("default output device changed");
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Bump("output device state changed");

    public void OnDeviceRemoved(string deviceId) => Bump("output device removed");

    public void OnDeviceAdded(string pwstrDeviceId)
    {
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }

    private void Bump(string reason)
    {
        Interlocked.Increment(ref _generation);
        _logger.LogDebug("Audio endpoint change: {Reason}", reason);
    }

    public void Dispose()
    {
        if (_enumerator is null)
        {
            return;
        }

        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch
        {
            // Best-effort on shutdown.
        }

        _enumerator.Dispose();
    }
}
