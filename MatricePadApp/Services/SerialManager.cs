using System.Diagnostics;
using System.IO.Ports;
using MatricePad.SerialCore;
using MatricePadApp.Diagnostics;
using MatricePadApp.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatricePadApp.Services;

/// <summary>
/// Owns the serial link to the board. Connecting happens on a dedicated
/// background thread (<see cref="ConnectionLoop"/>), never on the caller of
/// <see cref="Send"/>: while the board is unplugged, Send() just drops the
/// packet and returns false immediately, so the main loop never stalls on
/// discovery/open/handshake. Logging is per state *transition* (connected,
/// disconnected, waiting), not per attempt, so an unplugged board costs one
/// log line instead of thousands.
/// </summary>
public class SerialManager : ISerialManager, IDisposable
{
    // Mirrors PROTOCOL_VERSION in matrice_pad_tempo.ino -- bump both together
    // whenever SerialPacket's wire format (field count/order) changes.
    private const int ExpectedProtocolVersion = 1;

    // While disconnected, how often to look for the board. Cheap: only a
    // SerialPort.GetPortNames() call unless the port list actually changed.
    private const int DiscoveryPollMs = 1000;

    // Re-run the (comparatively expensive) WMI VID:PID query at least this
    // often even if the COM port list looks unchanged, in case a port name was
    // reused by a different device.
    private static readonly TimeSpan WmiRequeryInterval = TimeSpan.FromSeconds(30);

    // Process name of MatricePadApp.FirmwareUpdater -- it needs exclusive port
    // access while flashing, and the scheduled task's 5-minute repeat trigger
    // can relaunch this companion mid-flash, so never grab the port while it
    // is running.
    private const string FirmwareUpdaterProcessName = "MatricePadApp.FirmwareUpdater";

    private enum LinkState { Unknown, Connected, WaitingForBoard, PausedForUpdater, OpenFailing }

    private readonly MatricePadOptions _options;
    private readonly ILogger<SerialManager> _logger;
    private readonly Lock _lock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private SerialPort? _port;
    private Thread? _connectionThread;
    private CancellationTokenSource? _readCts;
    private LinkState _state = LinkState.Unknown;
    private string[] _lastPortNames = [];
    private DateTime _lastWmiQueryUtc = DateTime.MinValue;
    private int _connectionGeneration;

    public bool IsConnected
    {
        get
        {
            lock (_lock)
            {
                return _port is { IsOpen: true };
            }
        }
    }

    /// <summary>Incremented on every successful (re)connect.</summary>
    public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

    public event EventHandler<string>? LineReceived;

    public SerialManager(IOptions<MatricePadOptions> options, ILogger<SerialManager> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public void Start()
    {
        if (_connectionThread is not null)
        {
            return;
        }

        _connectionThread = new Thread(ConnectionLoop) { IsBackground = true, Name = "SerialConnection" };
        _connectionThread.Start();
    }

    public bool Send(string data)
    {
        lock (_lock)
        {
            if (_port is not { IsOpen: true })
            {
                return false;
            }

            try
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(data);
                _port.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            {
                _logger.LogWarning("Board disconnected (write failed: {Reason})", ex.Message);
                ClosePort();
                return false;
            }
        }
    }

    private void ConnectionLoop()
    {
        ThreadTracker.RegisterCurrent("SerialConnection");
        var token = _shutdown.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (IsConnected)
                {
                    // Nothing to do until the link drops -- ClosePort() wakes us.
                    _wake.WaitOne(5000);
                    continue;
                }

                if (IsFirmwareUpdaterRunning())
                {
                    SetState(LinkState.PausedForUpdater, "Firmware Updater is running; leaving the port alone until it exits");
                    _wake.WaitOne(DiscoveryPollMs * 2);
                    continue;
                }

                var portName = FindPortIfChanged();
                if (portName is null)
                {
                    SetState(LinkState.WaitingForBoard, "Waiting for the board to be plugged in");
                    _wake.WaitOne(DiscoveryPollMs);
                    continue;
                }

                if (!TryConnect(portName))
                {
                    // Force a fresh WMI lookup next time, but back off first.
                    _lastPortNames = [];
                    _wake.WaitOne(_options.ReconnectDelayMs);
                }
            }
            catch (Exception ex)
            {
                // Never let this thread die -- it's the only thing that reconnects.
                _logger.LogError(ex, "Unexpected error in serial connection loop");
                _wake.WaitOne(_options.ReconnectDelayMs);
            }
        }
    }

    /// <summary>
    /// Returns the board's port, but only pays for the WMI VID:PID query when
    /// the system's COM port list changed since the last look (or every
    /// <see cref="WmiRequeryInterval"/>). Returns null when nothing changed and
    /// the last query found nothing.
    /// </summary>
    private string? FindPortIfChanged()
    {
        var portNames = SerialPort.GetPortNames();
        Array.Sort(portNames, StringComparer.OrdinalIgnoreCase);

        if (_options.ComPort is { Length: > 0 } fixedPort)
        {
            return portNames.Contains(fixedPort, StringComparer.OrdinalIgnoreCase) ? fixedPort : null;
        }

        var now = DateTime.UtcNow;
        if (portNames.SequenceEqual(_lastPortNames, StringComparer.OrdinalIgnoreCase) &&
            now - _lastWmiQueryUtc < WmiRequeryInterval)
        {
            return null;
        }

        _lastPortNames = portNames;
        _lastWmiQueryUtc = now;
        return ArduinoPortFinder.FindCandidates(_options.ArduinoVidPidList).FirstOrDefault()?.PortName;
    }

    private bool TryConnect(string portName)
    {
        SerialPort port;
        try
        {
            port = ArduinoSerial.Open(portName, _options.BaudRate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // UnauthorizedAccess = something else has the port open (Arduino IDE
            // serial monitor, a second copy of this app). Keep retrying quietly.
            SetState(LinkState.OpenFailing, $"Found the board on {portName} but couldn't open it ({ex.Message}); will keep retrying");
            return false;
        }

        try
        {
            // Opening the port resets the board, and its own setup() has a
            // ~2s startup delay before it's reading serial at all -- wait that
            // out before the handshake, or VERSION? is missed while it boots.
            // Done outside _lock: Send() just drops packets meanwhile.
            if (_shutdown.Token.WaitHandle.WaitOne(2000))
            {
                port.Dispose();
                return false;
            }

            var firmware = PerformVersionHandshake(port);

            lock (_lock)
            {
                _port = port;
                StartReadLoop(port);
            }

            Interlocked.Increment(ref _connectionGeneration);
            _state = LinkState.Connected;
            _logger.LogInformation("Board connected on {Port} ({Firmware})", portName, firmware);
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                port.Dispose();
            }
            catch
            {
                // Best-effort.
            }

            SetState(LinkState.OpenFailing, $"Connection to {portName} failed during setup ({ex.Message}); will keep retrying");
            return false;
        }
    }

    // Best-effort: any failure here just means a less useful log line, it
    // never blocks the connection. Returns a short description for logging.
    private string PerformVersionHandshake(SerialPort port)
    {
        var result = FirmwareHandshake.Perform(port);
        switch (result.Outcome)
        {
            case HandshakeOutcome.Success when result.ProtocolVersion == ExpectedProtocolVersion:
                return $"firmware {result.FirmwareVersion}, protocol {result.ProtocolVersion}";
            case HandshakeOutcome.Success:
                _logger.LogWarning(
                    "Firmware protocol version mismatch: companion expects {Expected}, board reports {Actual} (firmware {Firmware})",
                    ExpectedProtocolVersion, result.ProtocolVersion, result.FirmwareVersion);
                return $"firmware {result.FirmwareVersion}, protocol {result.ProtocolVersion} MISMATCH";
            case HandshakeOutcome.NoResponse:
                return "no handshake response -- older firmware?";
            case HandshakeOutcome.UnrecognizedResponse:
                _logger.LogWarning("Unrecognized firmware handshake response: {Line}", result.RawResponse);
                return "unrecognized handshake response";
            default:
                _logger.LogWarning(result.Error, "Firmware handshake failed");
                return "handshake failed";
        }
    }

    // Caller must hold _lock.
    private void StartReadLoop(SerialPort port)
    {
        _readCts = new CancellationTokenSource();
        var token = _readCts.Token;
        var thread = new Thread(() =>
        {
            ThreadTracker.RegisterCurrent("SerialRead");
            while (!token.IsCancellationRequested && port.IsOpen)
            {
                try
                {
                    var line = port.ReadLine();
                    if (!string.IsNullOrEmpty(line))
                    {
                        _logger.LogDebug("[Panel] {Line}", line);
                        LineReceived?.Invoke(this, line);
                    }
                }
                catch (TimeoutException)
                {
                    // No data within ReadTimeout -- expected, keep polling.
                }
                catch (Exception ex)
                {
                    // Catch everything: a concurrent Send() failure can Close()
                    // this exact port out from under a blocked ReadLine(), which
                    // throws ObjectDisposedException, and any exception escaping
                    // this background thread would crash the whole process.
                    lock (_lock)
                    {
                        // Only close if we're still the active port -- a
                        // concurrent Send() failure may already have closed it.
                        if (_port == port)
                        {
                            _logger.LogWarning("Board disconnected (read failed: {Reason})", ex.Message);
                            ClosePort();
                        }
                    }

                    break;
                }
            }
        })
        { IsBackground = true, Name = "SerialRead" };
        thread.Start();
    }

    // Caller must hold _lock.
    private void ClosePort()
    {
        _readCts?.Cancel();
        try
        {
            _port?.Close();
        }
        catch
        {
            // Best-effort close.
        }

        _port = null;
        _state = LinkState.Unknown;
        _lastPortNames = [];
        _wake.Set();
    }

    private void SetState(LinkState state, string message)
    {
        if (_state == state)
        {
            return;
        }

        _state = state;
        _logger.LogInformation("{Message}", message);
    }

    private static bool IsFirmwareUpdaterRunning()
    {
        var processes = Process.GetProcessesByName(FirmwareUpdaterProcessName);
        foreach (var p in processes)
        {
            p.Dispose();
        }

        return processes.Length > 0;
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _wake.Set();
        lock (_lock)
        {
            ClosePort();
        }

        GC.SuppressFinalize(this);
    }
}
