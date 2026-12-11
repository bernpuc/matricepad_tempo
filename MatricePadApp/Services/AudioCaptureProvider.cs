using MatricePadApp.Diagnostics;
using MatricePadApp.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace MatricePadApp.Services;

public class AudioCaptureProvider : IAudioCaptureProvider, IDisposable
{
    private readonly AudioCaptureOptions _options;
    private readonly ILogger<AudioCaptureProvider> _logger;
    private readonly Lock _lock = new();
    private readonly int[] _levels;
    private readonly double[] _bandEdges;
    private readonly double[] _hannWindow;
    private readonly double _hannWindowSum;
    private readonly List<float> _sampleBuffer = [];
    private static readonly TimeSpan RestartRetryDelay = TimeSpan.FromSeconds(2);

    private readonly IAudioDeviceWatcher _deviceWatcher;
    private volatile WasapiLoopbackCapture? _capture;
    private bool _started;
    private bool _needsRestart;
    private bool _startFailureLogged;
    private volatile bool _captureThreadRegistered;
    private int _captureGeneration;
    private DateTime _nextRestartUtc = DateTime.MinValue;

    public AudioCaptureProvider(
        IOptions<MatricePadOptions> options,
        IAudioDeviceWatcher deviceWatcher,
        ILogger<AudioCaptureProvider> logger)
    {
        _options = options.Value.AudioCapture;
        _deviceWatcher = deviceWatcher;
        _logger = logger;
        _levels = new int[_options.NumBars];
        _bandEdges = LogSpace(_options.BandMinHz, _options.BandMaxHz, _options.NumBars + 1);
        _hannWindow = HannWindow(_options.ChunkSize);
        _hannWindowSum = _hannWindow.Sum();
    }

    public void Start()
    {
        _started = true;
        StartCapture();
    }

    /// <summary>
    /// Also the capture's self-healing hook: called every main-loop tick, so it
    /// restarts the loopback capture (rate-limited) if it stopped on its own --
    /// e.g. AUDCLNT_E_DEVICE_INVALIDATED when the output device goes away -- or
    /// if Windows switched the default output, which a running loopback capture
    /// doesn't follow by itself (it just goes silent on the old device).
    /// </summary>
    public int[] GetBarLevels()
    {
        if (_started &&
            (Volatile.Read(ref _needsRestart) || _captureGeneration != _deviceWatcher.Generation) &&
            DateTime.UtcNow >= _nextRestartUtc)
        {
            _nextRestartUtc = DateTime.UtcNow + RestartRetryDelay;
            StopCapture();
            StartCapture();
        }

        lock (_lock)
        {
            return (int[])_levels.Clone();
        }
    }

    private void StartCapture()
    {
        // Read the generation first so a change that lands mid-start still
        // triggers another restart on a later tick.
        _captureGeneration = _deviceWatcher.Generation;
        Volatile.Write(ref _needsRestart, false);
        _captureThreadRegistered = false;
        try
        {
            var capture = new WasapiLoopbackCapture();
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += (sender, e) =>
            {
                // Ignore the stop event of a capture we're replacing on purpose.
                if (!ReferenceEquals(sender, _capture))
                {
                    return;
                }

                _logger.LogWarning("Audio capture stopped ({Reason}); restarting", e.Exception?.Message ?? "no error");
                Volatile.Write(ref _needsRestart, true);
            };
            _capture = capture;
            capture.StartRecording();
            _logger.LogInformation("Audio capture started: {Format}", capture.WaveFormat);
            _startFailureLogged = false;
        }
        catch (Exception ex)
        {
            if (!_startFailureLogged)
            {
                _logger.LogWarning("Could not open the loopback device ({Reason}); will keep retrying", ex.Message);
                _startFailureLogged = true;
            }

            StopCapture();
            Volatile.Write(ref _needsRestart, true);
        }
    }

    private void StopCapture()
    {
        var capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnDataAvailable;
            try
            {
                capture.Dispose();
            }
            catch
            {
                // A capture on a vanished device can throw on teardown; nothing to do.
            }
        }

        lock (_lock)
        {
            _sampleBuffer.Clear();
            Array.Clear(_levels);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (sender is not WasapiCapture capture)
            {
                return;
            }

            if (!_captureThreadRegistered)
            {
                ThreadTracker.RegisterCurrent("AudioCapture+FFT");
                _captureThreadRegistered = true;
            }

            var format = capture.WaveFormat;
            var channels = format.Channels;
            var bytesPerSample = format.BitsPerSample / 8;
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
            var frameSize = bytesPerSample * channels;
            var frames = e.BytesRecorded / frameSize;

            for (var i = 0; i < frames; i++)
            {
                float sum = 0;
                var frameOffset = i * frameSize;
                for (var c = 0; c < channels; c++)
                {
                    var idx = frameOffset + c * bytesPerSample;
                    var sample = isFloat
                        ? BitConverter.ToSingle(e.Buffer, idx)
                        : BitConverter.ToInt16(e.Buffer, idx) / 32768f;
                    sum += sample;
                }

                _sampleBuffer.Add(sum / channels);
            }

            var chunkSize = _options.ChunkSize;
            while (_sampleBuffer.Count >= chunkSize)
            {
                ProcessChunk(_sampleBuffer.GetRange(0, chunkSize), format.SampleRate);
                _sampleBuffer.RemoveRange(0, chunkSize);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Audio capture frame error");
        }
    }

    private void ProcessChunk(List<float> chunk, int sampleRate)
    {
        var n = chunk.Count;
        var m = (int)Math.Log2(n);
        var fftBuffer = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            fftBuffer[i].X = (float)(chunk[i] * _hannWindow[i]);
            fftBuffer[i].Y = 0;
        }

        FastFourierTransform.FFT(true, m, fftBuffer);

        // NAudio's FastFourierTransform divides by N on the forward transform (unlike
        // numpy's rfft, which the dB-floor/ceiling constants and this normalization were
        // tuned against) -- multiply back by n to undo that before applying the window
        // energy normalization, so magnitude scale matches the Python original.
        var halfN = n / 2 + 1;
        var magnitude = new double[halfN];
        for (var i = 0; i < halfN; i++)
        {
            magnitude[i] = Math.Sqrt(fftBuffer[i].X * fftBuffer[i].X + fftBuffer[i].Y * fftBuffer[i].Y) * n * 2.0 / _hannWindowSum;
        }

        var instantLevels = BinToLevels(magnitude, sampleRate, n);

        lock (_lock)
        {
            for (var i = 0; i < _levels.Length; i++)
            {
                _levels[i] = Math.Max(instantLevels[i], _levels[i] - _options.DecayStepPerFrame);
            }
        }
    }

    private int[] BinToLevels(double[] magnitude, int sampleRate, int fftSize)
    {
        var numBars = _options.NumBars;
        var levels = new int[numBars];
        for (var bar = 0; bar < numBars; bar++)
        {
            var lo = _bandEdges[bar];
            var hi = _bandEdges[bar + 1];
            var isLastBar = bar == numBars - 1;
            var bandMag = 0.0;
            var any = false;
            for (var k = 0; k < magnitude.Length; k++)
            {
                var freq = k * (double)sampleRate / fftSize;
                var inBand = isLastBar ? (freq >= lo && freq <= hi) : (freq >= lo && freq < hi);
                if (!inBand)
                {
                    continue;
                }

                any = true;
                if (magnitude[k] > bandMag)
                {
                    bandMag = magnitude[k];
                }
            }

            var db = 20.0 * Math.Log10((any ? bandMag : 0.0) + 1e-9);
            db = Math.Clamp(db, _options.DbFloor, _options.DbCeiling);
            levels[bar] = (int)Math.Round((db - _options.DbFloor) / (_options.DbCeiling - _options.DbFloor) * 100);
        }

        return levels;
    }

    private static double[] LogSpace(double min, double max, int count)
    {
        var result = new double[count];
        var logMin = Math.Log10(min);
        var logMax = Math.Log10(max);
        for (var i = 0; i < count; i++)
        {
            result[i] = Math.Pow(10, logMin + (logMax - logMin) * i / (count - 1));
        }

        return result;
    }

    private static double[] HannWindow(int size)
    {
        var window = new double[size];
        for (var i = 0; i < size; i++)
        {
            window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1));
        }

        return window;
    }

    public void Dispose()
    {
        _started = false;
        StopCapture();
        GC.SuppressFinalize(this);
    }
}
