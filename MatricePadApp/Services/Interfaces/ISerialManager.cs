namespace MatricePadApp.Services.Interfaces;

public interface ISerialManager
{
    bool IsConnected { get; }

    /// <summary>Incremented on every successful (re)connect, so callers can resend full state.</summary>
    int ConnectionGeneration { get; }

    /// <summary>Starts the background connection loop. Idempotent.</summary>
    void Start();

    /// <summary>
    /// Writes to the board if connected. Never blocks waiting for a connection:
    /// returns false immediately (packet dropped) while the board is absent.
    /// </summary>
    bool Send(string data);

    event EventHandler<string>? LineReceived;
}
