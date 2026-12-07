using MatricePadApp.Models;
using MatricePadApp.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.CoreAudioApi;

namespace MatricePadApp.Services;

/// <summary>
/// Polls the default output device's master volume/mute. The device is
/// acquired lazily and re-acquired whenever Windows switches/removes the
/// default output (via <see cref="IAudioDeviceWatcher"/>) or a read fails, so
/// neither "no audio device at startup" nor "headset unplugged" can take the
/// app down or leave it reporting a dead device's volume forever.
/// </summary>
public class AudioStateProvider(
    IOptions<MatricePadOptions> options,
    IAudioDeviceWatcher deviceWatcher,
    ILogger<AudioStateProvider> logger) : IAudioStateProvider, IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly MatricePadOptions _options = options.Value;
    private readonly Lock _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private int _deviceGeneration = -1;
    private AudioState _cached = new(0, false);
    private DateTime _nextRefreshUtc = DateTime.MinValue;
    private bool _failureLogged;

    public AudioState GetCurrent()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (now < _nextRefreshUtc)
            {
                return _cached;
            }

            _nextRefreshUtc = now.AddMilliseconds(_options.SystemVolumePollIntervalMs);

            try
            {
                if (_device is null || _deviceGeneration != deviceWatcher.Generation)
                {
                    AcquireDevice();
                }

                var endpointVolume = _device!.AudioEndpointVolume; // non-null: AcquireDevice() throws instead of leaving it null
                _cached = new AudioState(
                    (int)Math.Round(endpointVolume.MasterVolumeLevelScalar * 100),
                    endpointVolume.Mute);

                if (_failureLogged)
                {
                    logger.LogInformation("Volume readout recovered on {Device}", _device.FriendlyName);
                    _failureLogged = false;
                }
            }
            catch (Exception ex)
            {
                ReleaseDevice();
                _nextRefreshUtc = now + RetryDelay;
                if (!_failureLogged)
                {
                    logger.LogWarning("Can't read the default output device's volume ({Reason}); will keep retrying", ex.Message);
                    _failureLogged = true;
                }
            }

            return _cached;
        }
    }

    // Caller must hold _lock.
    private void AcquireDevice()
    {
        ReleaseDevice();
        // Read the generation *before* acquiring, so a change that lands
        // mid-acquire still triggers another re-acquire next poll.
        _deviceGeneration = deviceWatcher.Generation;
        _enumerator ??= new MMDeviceEnumerator();
        _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    // Caller must hold _lock.
    private void ReleaseDevice()
    {
        try
        {
            _device?.Dispose();
        }
        catch
        {
            // A device that's already gone can throw on release; nothing to do.
        }

        _device = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            ReleaseDevice();
            _enumerator?.Dispose();
            _enumerator = null;
        }

        GC.SuppressFinalize(this);
    }
}
