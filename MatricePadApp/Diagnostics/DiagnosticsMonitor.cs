using System.Diagnostics;
using MatricePadApp.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatricePadApp.Diagnostics;

/// <summary>
/// Self-diagnostics, added after a field incident (2026-12-11) where the
/// companion sat at ~1.3 cores of CPU for ~2 hours and the logs couldn't say
/// why. Samples once a minute (all thresholds below are the
/// <see cref="DiagnosticsOptions"/> defaults, configurable under
/// "MatricePad:Diagnostics"):
/// <list type="bullet">
/// <item>Every 15 min, an Information "health" line: CPU, handles, threads,
/// memory, GC heap, and media-poll stats -- so slow growth (leaks) is visible
/// across days of uptime.</item>
/// <item>Any minute above 50% of one core: a
/// Warning with the top threads by CPU, named via <see cref="ThreadTracker"/>.</item>
/// <item>5 such minutes in a row: a
/// Critical line and FailFast, same recovery path as Worker's hang watchdog --
/// the scheduled task's 5-minute repeat restarts us. Normal load is ~2% of one
/// core, so this only trips on a genuinely runaway state.</item>
/// </list>
/// </summary>
public sealed class DiagnosticsMonitor(
    MediaInfoProvider mediaInfoProvider,
    IOptions<MatricePadOptions> options,
    ILogger<DiagnosticsMonitor> logger) : BackgroundService
{
    private const int TopThreadsToLog = 5;

    private readonly DiagnosticsOptions _options = options.Value.Diagnostics;
    private TimeSpan SampleInterval => TimeSpan.FromSeconds(Math.Max(1, _options.SampleIntervalSeconds));
    private int HealthLogEveryNSamples => Math.Max(1, _options.HealthLogEverySamples);
    private double HighCpuCoreFraction => _options.HighCpuPercentOfCore / 100.0;
    private int HighCpuSamplesBeforeRestart => Math.Max(1, _options.HighCpuSamplesBeforeRestart);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var process = Process.GetCurrentProcess();
        var lastSampleUtc = DateTime.UtcNow;
        var lastCpu = process.TotalProcessorTime;
        var lastThreadCpu = SnapshotThreadCpu(process);
        var samples = 0;
        var highCpuStreak = 0;

        using var timer = new PeriodicTimer(SampleInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                process.Refresh();
                var nowUtc = DateTime.UtcNow;
                var wall = nowUtc - lastSampleUtc;
                var cpu = process.TotalProcessorTime;
                var threadCpu = SnapshotThreadCpu(process);

                // A wall gap far beyond the interval means the machine slept;
                // skip judging CPU over that window.
                var slept = wall > SampleInterval * 3;
                var coreFraction = slept ? 0 : (cpu - lastCpu).TotalMilliseconds / wall.TotalMilliseconds;

                if (coreFraction >= HighCpuCoreFraction)
                {
                    highCpuStreak++;
                    logger.LogWarning(
                        "High CPU: {CorePct:F0}% of one core ({TotalPct:F1}% of total) over the last {Seconds:F0}s; top threads: {Threads}",
                        coreFraction * 100, coreFraction * 100 / Environment.ProcessorCount, wall.TotalSeconds,
                        DescribeTopThreads(lastThreadCpu, threadCpu, wall));

                    if (highCpuStreak >= HighCpuSamplesBeforeRestart)
                    {
                        logger.LogCritical(
                            "CPU has stayed above {Threshold:F0}% of one core for {Samples} consecutive samples -- exiting so the scheduled task can restart the companion. {Health}",
                            HighCpuCoreFraction * 100, highCpuStreak, DescribeHealth(process, coreFraction));
                        Environment.FailFast($"MatricePadApp runaway CPU for {highCpuStreak} samples");
                    }
                }
                else
                {
                    highCpuStreak = 0;
                }

                samples++;
                if (samples % HealthLogEveryNSamples == 0)
                {
                    logger.LogInformation("Health: {Health}", DescribeHealth(process, coreFraction));
                }

                lastSampleUtc = nowUtc;
                lastCpu = cpu;
                lastThreadCpu = threadCpu;
            }
            catch (Exception ex)
            {
                // Diagnostics must never take the app down on their own.
                logger.LogDebug(ex, "Diagnostics sample failed");
            }
        }
    }

    private string DescribeHealth(Process process, double coreFraction)
    {
        var media = mediaInfoProvider.GetPollStatus();
        var lastMediaSuccess = media.LastSuccessUtc is { } t
            ? $"{(DateTime.UtcNow - t).TotalSeconds:F0}s ago"
            : "never";
        return $"cpu={coreFraction * 100:F1}% of one core, " +
               $"uptime={(DateTime.Now - process.StartTime).TotalHours:F1}h, " +
               $"handles={process.HandleCount}, threads={process.Threads.Count}, " +
               $"private={process.PrivateMemorySize64 / (1024 * 1024)}MB, " +
               $"gcHeap={GC.GetTotalMemory(false) / (1024 * 1024)}MB, " +
               $"gcCounts={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, " +
               $"mediaPoll ok={media.Successes} failed={media.Failures} streak={media.ConsecutiveFailures} " +
               $"managers={media.ManagerRequests} lastOk={lastMediaSuccess}";
    }

    private static Dictionary<int, TimeSpan> SnapshotThreadCpu(Process process)
    {
        var result = new Dictionary<int, TimeSpan>();
        foreach (ProcessThread thread in process.Threads)
        {
            try
            {
                result[thread.Id] = thread.TotalProcessorTime;
            }
            catch (Exception)
            {
                // Thread exited between enumeration and read.
            }
        }

        return result;
    }

    private static string DescribeTopThreads(Dictionary<int, TimeSpan> before, Dictionary<int, TimeSpan> after, TimeSpan wall)
    {
        var top = after
            .Select(kv => (Id: kv.Key, Delta: kv.Value - before.GetValueOrDefault(kv.Key)))
            .Where(x => x.Delta > TimeSpan.Zero)
            .OrderByDescending(x => x.Delta)
            .Take(TopThreadsToLog)
            .Select(x => $"{ThreadTracker.NameOf(x.Id)} [tid {x.Id}] {x.Delta.TotalMilliseconds / wall.TotalMilliseconds * 100:F0}%");
        return string.Join(", ", top);
    }
}
