namespace MatricePadApp.Services.Interfaces;

/// <summary>
/// Tracks changes to Windows' audio render endpoints (default device switched,
/// device unplugged/disabled). Consumers holding an MMDevice or capture client
/// compare <see cref="Generation"/> against the value they captured with and
/// rebuild when it differs.
/// </summary>
public interface IAudioDeviceWatcher
{
    int Generation { get; }
}
