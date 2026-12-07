namespace MatricePadApp.Logging;

/// <summary>
/// Minimal rolling-by-date file sink. Per-user app (%APPDATA%), not a service,
/// so there's deliberately no Windows Event Log provider (Program.cs clears the
/// host's default providers, EventLog included, and registers only this one).
/// Keeps the last 14 days of daily files.
///
/// Level filtering is delegated entirely to the standard "Logging:File:LogLevel"
/// config section (via this ProviderAlias) rather than a constructor argument --
/// a level baked in here would be silently overridden anyway, since the generic
/// host's filtering pipeline gates every provider on "Logging:LogLevel:Default"
/// before this provider's Log() is ever called unless a provider-specific rule exists.
/// </summary>
[ProviderAlias("File")]
public sealed class FileLoggerProvider(string logDirectory) : ILoggerProvider
{
    private readonly Lock _writeLock = new();

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    // Daily files older than this are deleted when a new day's file is started.
    private const int RetentionDays = 14;

    private DateOnly _currentDay;

    internal void Write(string line)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var path = Path.Combine(logDirectory, $"matricepad-{today:yyyy-MM-dd}.log");
        lock (_writeLock)
        {
            try
            {
                if (today != _currentDay)
                {
                    Directory.CreateDirectory(logDirectory);
                    _currentDay = today;
                    PruneOldLogs(today);
                }

                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // Logging must never take the app down (disk full, file locked
                // by an editor/AV scanner) -- drop the line.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }
        }
    }

    // Caller must hold _writeLock.
    private void PruneOldLogs(DateOnly today)
    {
        var cutoff = today.AddDays(-RetentionDays);
        foreach (var file in Directory.EnumerateFiles(logDirectory, "matricepad-*.log"))
        {
            var stamp = Path.GetFileNameWithoutExtension(file)["matricepad-".Length..];
            if (DateOnly.TryParseExact(stamp, "yyyy-MM-dd", out var day) && day < cutoff)
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Try again at the next day rollover.
                }
                catch (UnauthorizedAccessException)
                {
                    // Same.
                }
            }
        }
    }

    public void Dispose()
    {
    }
}

internal sealed class FileLogger(FileLoggerProvider provider, string categoryName) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    // The host's logging pipeline already applies "Logging:File:LogLevel" (via the
    // FileLoggerProvider's ProviderAlias) before Log() is ever called, so this is
    // always true -- there's no independent level to gate here.
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] {categoryName}: {formatter(state, exception)}";
        if (exception is not null)
        {
            line += Environment.NewLine + exception;
        }

        provider.Write(line);
    }
}
