using System.Diagnostics;
using System.Text;
using MatricePadApp.Diagnostics;
using MatricePadApp.Models;
using MatricePadApp.Native;
using MatricePadApp.Services.Interfaces;
using MatricePadApp.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Windows.Media.Control;

namespace MatricePadApp.Services;

public class MediaInfoProvider : IMediaInfoProvider, IDisposable
{
    private readonly MatricePadOptions _options;
    private readonly ILogger<MediaInfoProvider> _logger;
    private readonly HashSet<string> _browserProcessNames;
    private readonly HashSet<string> _noisyWindowTitles;
    private readonly HashSet<string> _voiceCallProcessNames;

    private readonly Lock _winRtLock = new();
    private MediaInfo? _winRtInfo;
    private MediaInfo? _lastPlaying;

    private readonly Lock _titleLock = new();
    private string _windowTitleCache = "No media playing";
    private DateTime _windowTitleNextRefreshUtc = DateTime.MinValue;

    private Thread? _pollThread;
    private CancellationTokenSource? _pollCts;

    // --- WinRT poll resilience ---
    // Every WinRT call is cross-process (to Windows' media broker, then usually
    // into Chrome). Seen in the field: after ~2 days of uptime, RequestAsync()
    // started hanging ~11s then failing with RPC_E_CALL_CANCELED (0x80010002)
    // for hours, alongside a CPU spike. So: one manager, reused; every async
    // step time-boxed; exponential back-off while failing.
    private static readonly TimeSpan WinRtCallTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private int _consecutiveFailures;
    private DateTime? _failureStreakStartUtc;
    private long _pollSuccesses;
    private long _pollFailures;
    private long _managerRequests;
    private long _lastSuccessTicksUtc;

    // --- Window-title check device (re-acquired when the default output changes) ---
    private readonly IAudioDeviceWatcher _deviceWatcher;
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _titleDevice;
    private int _titleDeviceGeneration = -1;

    public MediaInfoProvider(
        IOptions<MatricePadOptions> options,
        IAudioDeviceWatcher deviceWatcher,
        ILogger<MediaInfoProvider> logger)
    {
        _options = options.Value;
        _deviceWatcher = deviceWatcher;
        _logger = logger;
        _browserProcessNames = new HashSet<string>(_options.BrowserProcessNames, StringComparer.OrdinalIgnoreCase);
        _noisyWindowTitles = new HashSet<string>(_options.NoisyWindowTitles, StringComparer.OrdinalIgnoreCase);
        _voiceCallProcessNames = new HashSet<string>(_options.VoiceCallProcessNames, StringComparer.OrdinalIgnoreCase);
    }

    public void Start()
    {
        _pollCts = new CancellationTokenSource();
        _pollThread = new Thread(() => WinRtPollLoop(_pollCts.Token)) { IsBackground = true, Name = "WinRtPoll" };
        _pollThread.Start();
    }

    /// <summary>Snapshot for <see cref="Diagnostics.DiagnosticsMonitor"/>.</summary>
    public MediaPollStatus GetPollStatus()
    {
        var lastSuccessTicks = Interlocked.Read(ref _lastSuccessTicksUtc);
        return new MediaPollStatus(
            Interlocked.Read(ref _pollSuccesses),
            Interlocked.Read(ref _pollFailures),
            Volatile.Read(ref _consecutiveFailures),
            Interlocked.Read(ref _managerRequests),
            lastSuccessTicks == 0 ? null : new DateTime(lastSuccessTicks, DateTimeKind.Utc));
    }

    public MediaInfo? GetCurrent()
    {
        var windowTitle = GetWindowTitleCached();

        MediaInfo? winRtInfo;
        MediaInfo? lastPlaying;
        lock (_winRtLock)
        {
            winRtInfo = _winRtInfo;
            lastPlaying = _lastPlaying;
        }

        if (windowTitle == "")
        {
            // Browser is active — use WinRT metadata. Song/artist parsing only happens
            // when a title is present, but Status (used for Paused persistence by the
            // Worker) is preserved either way, matching the Python original.
            if (winRtInfo is null)
            {
                return null;
            }

            var title = "";
            var artist = "";
            if (winRtInfo.Title.Length > 0)
            {
                (artist, title) = WinRtTitleParser.Parse(winRtInfo.Title, winRtInfo.Artist);
            }

            return winRtInfo with { Title = title, Artist = artist };
        }

        if (windowTitle == "No media playing")
        {
            // No active audio session — retain last known playing track as a paused
            // display, but only if it actually had a title (matches Python: the
            // paused-persistence flag only fires alongside a non-empty last title).
            if (lastPlaying is null || lastPlaying.Title.Length == 0)
            {
                return null;
            }

            var (lastArtist, lastTitle) = WinRtTitleParser.Parse(lastPlaying.Title, lastPlaying.Artist);
            return lastPlaying with { Status = PlaybackStatus.Paused, Title = lastTitle, Artist = lastArtist };
        }

        // Non-browser app is playing — its window title is the source
        var (song, parsedArtist) = WindowTitleParser.Parse(windowTitle);
        if (parsedArtist == "")
        {
            parsedArtist = windowTitle;
        }

        return new MediaInfo(song, parsedArtist, "", PlaybackStatus.Unknown, 0, 0);
    }

    // --- WinRT polling ---

    private void WinRtPollLoop(CancellationToken token)
    {
        ThreadTracker.RegisterCurrent("WinRtPoll");
        var noneCount = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var info = PollMediaInfoAsync(token).GetAwaiter().GetResult();
                OnPollSucceeded();
                if (info is not null)
                {
                    noneCount = 0;
                    lock (_winRtLock)
                    {
                        _winRtInfo = info;
                        if (info.Status == PlaybackStatus.Playing)
                        {
                            _lastPlaying = info;
                        }
                    }

                    _logger.LogDebug("WinRT metadata: '{Title}' by '{Artist}' status={Status}", info.Title, info.Artist, info.Status);
                }
                else
                {
                    noneCount++;
                    if (noneCount >= _options.PausedSessionClearCountdown)
                    {
                        noneCount = 0;
                        lock (_winRtLock)
                        {
                            _winRtInfo = null;
                            _lastPlaying = null;
                        }
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                OnPollFailed(ex);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            token.WaitHandle.WaitOne(NextPollDelay());
        }
    }

    // Normal interval while healthy; doubles per consecutive failure, capped,
    // so a stuck media broker gets one probe a minute instead of one every 3s.
    private TimeSpan NextPollDelay()
    {
        var baseDelay = TimeSpan.FromMilliseconds(_options.WinRtPollIntervalMs);
        var failures = Volatile.Read(ref _consecutiveFailures);
        if (failures == 0)
        {
            return baseDelay;
        }

        var factor = Math.Pow(2, Math.Min(failures, 10));
        var backoff = TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * factor);
        return backoff < MaxBackoff ? backoff : MaxBackoff;
    }

    private void OnPollSucceeded()
    {
        Interlocked.Increment(ref _pollSuccesses);
        Interlocked.Exchange(ref _lastSuccessTicksUtc, DateTime.UtcNow.Ticks);
        var failures = Interlocked.Exchange(ref _consecutiveFailures, 0);
        if (failures > 0)
        {
            var since = _failureStreakStartUtc;
            _failureStreakStartUtc = null;
            _logger.LogInformation(
                "Media session polling recovered after {Failures} failed attempts over {Minutes:F1} min",
                failures, since is null ? 0 : (DateTime.UtcNow - since.Value).TotalMinutes);
        }
    }

    private void OnPollFailed(Exception ex)
    {
        Interlocked.Increment(ref _pollFailures);
        var failures = Interlocked.Increment(ref _consecutiveFailures);

        // Drop the manager: if the broker connection is what went bad, the
        // next attempt starts from a fresh one rather than reusing a dead proxy.
        _sessionManager = null;

        if (failures == 1)
        {
            _failureStreakStartUtc = DateTime.UtcNow;
            _logger.LogWarning(ex, "Media session polling failed; backing off (up to {Max}s between attempts) until it recovers", MaxBackoff.TotalSeconds);
        }
        else
        {
            _logger.LogDebug("Media session poll failure #{Failures}: {Reason}", failures, ex.Message);
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSessionManager> GetSessionManagerAsync(CancellationToken token)
    {
        if (_sessionManager is { } existing)
        {
            return existing;
        }

        Interlocked.Increment(ref _managerRequests);
        var manager = await WithTimeout(GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(), token);
        _sessionManager = manager;
        return manager;
    }

    // Time-boxes one async WinRT step. On timeout the WinRT operation itself is
    // abandoned (not every one supports cancellation), but the poll thread is
    // freed and the failure counted, so it can never block indefinitely.
    private static async Task<T> WithTimeout<T>(Task<T> task, CancellationToken token) =>
        await task.WaitAsync(WinRtCallTimeout, token);

    private async Task<MediaInfo?> PollMediaInfoAsync(CancellationToken token)
    {
        var manager = await GetSessionManagerAsync(token);

        GlobalSystemMediaTransportControlsSession? chosen = null;
        foreach (var session in manager.GetSessions())
        {
            try
            {
                var playbackInfo = session.GetPlaybackInfo();
                if (playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    chosen = session;
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WinRT session inspect error");
            }
        }

        chosen ??= manager.GetCurrentSession();
        if (chosen is null)
        {
            return null;
        }

        var chosenPlaybackInfo = chosen.GetPlaybackInfo();
        var status = chosenPlaybackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
        var props = await WithTimeout(chosen.TryGetMediaPropertiesAsync().AsTask(), token);

        var positionSec = 0;
        var durationSec = 0;
        try
        {
            var timeline = chosen.GetTimelineProperties();
            var position = timeline.Position;
            if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            {
                var elapsedSinceUpdate = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                if (elapsedSinceUpdate > TimeSpan.Zero)
                {
                    position += elapsedSinceUpdate;
                }
            }

            positionSec = (int)position.TotalSeconds;
            durationSec = (int)timeline.EndTime.TotalSeconds;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinRT timeline read error");
        }

        var mappedStatus = status switch
        {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlaybackStatus.Playing,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlaybackStatus.Paused,
            _ => PlaybackStatus.Unknown,
        };

        return new MediaInfo(
            props.Title ?? "",
            props.Artist ?? "",
            props.AlbumArtist ?? "",
            mappedStatus,
            positionSec,
            durationSec);
    }

    // --- Window title polling ---

    private string GetWindowTitleCached()
    {
        lock (_titleLock)
        {
            var now = DateTime.UtcNow;
            if (now >= _windowTitleNextRefreshUtc)
            {
                _windowTitleCache = ComputeAudioPlayingWindowTitle();
                _windowTitleNextRefreshUtc = now.AddMilliseconds(_options.WindowTitlePollIntervalMs);
            }

            return _windowTitleCache;
        }
    }

    private string ComputeAudioPlayingWindowTitle()
    {
        try
        {
            var device = GetTitleDevice();
            var sessionManager = device.AudioSessionManager;
            // AudioSessionManager caches its session list; refresh so newly
            // started apps show up.
            sessionManager.RefreshSessions();
            var sessions = sessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                if (session.State != AudioSessionState.AudioSessionStateActive)
                {
                    continue;
                }

                uint pid;
                try
                {
                    pid = session.GetProcessID;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to read audio session process id");
                    continue;
                }

                if (pid == 0)
                {
                    continue;
                }

                string processName;
                try
                {
                    processName = Process.GetProcessById((int)pid).ProcessName;
                }
                catch (Exception)
                {
                    continue;
                }

                if (_browserProcessNames.Contains(processName))
                {
                    return "";
                }

                if (_voiceCallProcessNames.Contains(processName))
                {
                    // These apps keep their render session active for the whole call, but
                    // (unlike media players) their window title never carries song/artist
                    // info -- Discord in particular is usually tray-only with no visible
                    // window at all. Skip the window-title lookup entirely and show a
                    // fixed, call-relevant label instead of falling through to "No media
                    // playing" (which would keep displaying whatever track last played).
                    return $"{processName} - Voice Call";
                }

                var title = FindLongestVisibleWindowTitle(pid);
                if (title is not null)
                {
                    return title;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Window title poll error");
            ReleaseTitleDevice();
        }

        return "No media playing";
    }

    // Caller must hold _titleLock. One enumerator and device reused across
    // polls (previously both were created and torn down every second),
    // re-acquired when Windows changes/removes the default output.
    private MMDevice GetTitleDevice()
    {
        if (_titleDevice is null || _titleDeviceGeneration != _deviceWatcher.Generation)
        {
            ReleaseTitleDevice();
            _titleDeviceGeneration = _deviceWatcher.Generation;
            _enumerator ??= new MMDeviceEnumerator();
            _titleDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        return _titleDevice;
    }

    // Caller must hold _titleLock.
    private void ReleaseTitleDevice()
    {
        try
        {
            _titleDevice?.Dispose();
        }
        catch
        {
            // A vanished device can throw on release; nothing to do.
        }

        _titleDevice = null;
    }

    private string? FindLongestVisibleWindowTitle(uint targetPid)
    {
        var titles = new List<string>();
        var buffer = new StringBuilder(512);

        bool Callback(nint hWnd, nint lParam)
        {
            if (!Win32.IsWindowVisible(hWnd))
            {
                return true;
            }

            Win32.GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid != targetPid)
            {
                return true;
            }

            buffer.Clear();
            var len = Win32.GetWindowText(hWnd, buffer, buffer.Capacity);
            if (len == 0)
            {
                return true;
            }

            var title = buffer.ToString();
            if (!string.IsNullOrWhiteSpace(title) && !_noisyWindowTitles.Contains(title))
            {
                titles.Add(title);
            }

            return true;
        }

        Win32.EnumWindows(Callback, 0);

        return titles.Count > 0 ? titles.OrderByDescending(t => t.Length).First() : null;
    }

    public void Dispose()
    {
        _pollCts?.Cancel();
        lock (_titleLock)
        {
            ReleaseTitleDevice();
            _enumerator?.Dispose();
            _enumerator = null;
        }

        GC.SuppressFinalize(this);
    }
}

public sealed record MediaPollStatus(
    long Successes,
    long Failures,
    int ConsecutiveFailures,
    long ManagerRequests,
    DateTime? LastSuccessUtc);
