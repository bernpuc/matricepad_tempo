using System.Collections.Concurrent;
using MatricePadApp.Native;

namespace MatricePadApp.Diagnostics;

/// <summary>
/// Maps OS thread IDs to friendly names, so <see cref="DiagnosticsMonitor"/>
/// can say *which* part of the app is burning CPU. Process.Threads only
/// exposes OS thread IDs, and our long-lived threads (serial, WinRT poll,
/// NAudio's capture thread, the main loop's current thread-pool thread)
/// register themselves here.
/// </summary>
public static class ThreadTracker
{
    private static readonly ConcurrentDictionary<uint, string> Names = new();

    public static void RegisterCurrent(string name) => Names[Win32.GetCurrentThreadId()] = name;

    public static string NameOf(int osThreadId) =>
        Names.TryGetValue((uint)osThreadId, out var name) ? name : "other (runtime/COM/thread pool)";
}
