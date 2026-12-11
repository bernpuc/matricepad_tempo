using MatricePadApp.Diagnostics;
using MatricePadApp.Models;
using MatricePadApp.Services;
using MatricePadApp.Services.Interfaces;
using MatricePadApp.Text;
using Microsoft.Extensions.Options;

namespace MatricePadApp;

public class Worker(
    IAudioStateProvider audioStateProvider,
    MediaInfoProvider mediaInfoProvider,
    AudioCaptureProvider audioCaptureProvider,
    ISerialManager serialManager,
    IOptions<MatricePadOptions> options,
    ILogger<Worker> logger) : BackgroundService
{
    private readonly MatricePadOptions _options = options.Value;

    private const double MaxExtrapolationSeconds = 4.0;
    private int? _lastRawPositionSec;
    private DateTime? _lastPositionChangeTimeUtc;

    private string _lastSentPacket = "";
    private DateTime _lastSendTimeUtc = DateTime.MinValue;
    private int _lastConnectionGeneration;

    // Hang watchdog: if the main loop hasn't completed a tick in this long,
    // something is wedged (a COM call into the audio stack, a driver-level
    // serial hang). Nothing in-process can reliably unstick that, so log it and
    // terminate -- the scheduled task's 5-minute repeat trigger restarts us.
    private static readonly TimeSpan HangThreshold = TimeSpan.FromSeconds(60);
    private long _lastTickCompletedTicks = DateTime.UtcNow.Ticks;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("MatricePadApp {Version} starting", typeof(Worker).Assembly.GetName().Version);
        StartHangWatchdog(stoppingToken);
        serialManager.Start();

        // Each of these performs its own first-time audio-subsystem COM
        // initialization on its own thread; starting them at the same instant
        // is a known crash risk, so stagger by ~1s (see docs/spec-windows-app.md §9).
        mediaInfoProvider.Start();
        await Task.Delay(1000, stoppingToken);
        audioCaptureProvider.Start();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.MainLoopIntervalMs));
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // PeriodicTimer continuations can land on any thread-pool
                // thread; re-register each tick so CPU attribution follows it. A pool
                // thread keeps this label after it moves on to other work, hence
                // "(pool thread)" -- treat its CPU as main loop *or* other pool work.
                ThreadTracker.RegisterCurrent("MainLoop (pool thread)");
                Tick();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled exception in main loop");
            }

            Interlocked.Exchange(ref _lastTickCompletedTicks, DateTime.UtcNow.Ticks);
        }

        logger.LogInformation("MatricePadApp stopping");
    }

    private void Tick()
    {
        var audioState = audioStateProvider.GetCurrent();
        var mediaInfo = mediaInfoProvider.GetCurrent();
        var barLevels = audioCaptureProvider.GetBarLevels();

        var elapsedSec = GetSmoothedElapsed(mediaInfo);
        var durationSec = mediaInfo?.DurationSec ?? 0;

        var song = mediaInfo is null ? "" : AsciiSanitizer.Sanitize(mediaInfo.Title.Trim());
        var artist = mediaInfo is null ? "" : AsciiSanitizer.Sanitize(mediaInfo.Artist.Trim());
        var paused = mediaInfo?.Status == PlaybackStatus.Paused;

        var packet = new SerialPacket(song, artist, audioState.Volume, audioState.IsMuted, paused, barLevels, elapsedSec, durationSec);
        var encoded = packet.Encode();

        var now = DateTime.UtcNow;
        var contentChanged = encoded != _lastSentPacket;

        // A fresh connection (board just plugged in / reset) shows "Waiting
        // for data..." until it gets a packet -- send one right away rather
        // than waiting out the keepalive interval.
        var connectionGeneration = serialManager.ConnectionGeneration;
        var reconnected = connectionGeneration != _lastConnectionGeneration;

        if (contentChanged || reconnected || (now - _lastSendTimeUtc).TotalMilliseconds >= _options.KeepaliveIntervalMs)
        {
            // Only record the packet as sent if it actually went out, so a
            // dropped packet (board absent) is retried on the next tick.
            if (serialManager.Send(encoded))
            {
                logger.Log(LogLevel.Debug, contentChanged ? "Packet sent (content change): {Packet}" : "Keepalive sent: {Packet}", encoded.TrimEnd('\n'));
                _lastSentPacket = encoded;
                _lastSendTimeUtc = now;
                _lastConnectionGeneration = connectionGeneration;
            }
        }
    }

    private void StartHangWatchdog(CancellationToken stoppingToken)
    {
        var checkInterval = TimeSpan.FromSeconds(10);
        var thread = new Thread(() =>
        {
            ThreadTracker.RegisterCurrent("HangWatchdog");
            var lastCheckUtc = DateTime.UtcNow;
            while (!stoppingToken.WaitHandle.WaitOne(checkInterval))
            {
                var nowUtc = DateTime.UtcNow;
                if (nowUtc - lastCheckUtc > checkInterval * 3)
                {
                    // This thread itself overslept: the machine was asleep or
                    // hibernating, not hung. Give the main loop a fresh window.
                    Interlocked.Exchange(ref _lastTickCompletedTicks, nowUtc.Ticks);
                }

                lastCheckUtc = nowUtc;
                var lastTick = new DateTime(Interlocked.Read(ref _lastTickCompletedTicks), DateTimeKind.Utc);
                var stalledFor = nowUtc - lastTick;
                if (stalledFor > HangThreshold)
                {
                    logger.LogCritical(
                        "Main loop has not completed a tick in {Seconds:F0}s -- exiting so the scheduled task can restart the companion",
                        stalledFor.TotalSeconds);
                    // FailFast rather than a graceful exit: graceful shutdown waits
                    // on the very loop that's hung. The file logger writes
                    // synchronously, so the line above is already on disk.
                    Environment.FailFast($"MatricePadApp main loop hung for {stalledFor.TotalSeconds:F0}s");
                }
            }
        })
        { IsBackground = true, Name = "HangWatchdog" };
        thread.Start();
    }

    /// <summary>
    /// The WinRT polling loop only refreshes PositionSec every WinRtPollIntervalMs, so
    /// reading it every 50ms tick sees a stair-step. Extrapolate forward from the last
    /// observed change using wall-clock time, capped so a source that never updates its
    /// position settles to a small, bounded offset instead of drifting forever.
    /// </summary>
    private int GetSmoothedElapsed(MediaInfo? mediaInfo)
    {
        if (mediaInfo is null)
        {
            _lastRawPositionSec = null;
            _lastPositionChangeTimeUtc = null;
            return 0;
        }

        var rawPosition = mediaInfo.PositionSec;
        var now = DateTime.UtcNow;

        if (rawPosition != _lastRawPositionSec)
        {
            _lastRawPositionSec = rawPosition;
            _lastPositionChangeTimeUtc = now;
        }

        if (mediaInfo.Status == PlaybackStatus.Playing)
        {
            var elapsedSinceChange = (now - _lastPositionChangeTimeUtc!.Value).TotalSeconds;
            var extrapolated = Math.Min(elapsedSinceChange, MaxExtrapolationSeconds);
            return (int)(_lastRawPositionSec!.Value + extrapolated);
        }

        return _lastRawPositionSec!.Value;
    }
}
