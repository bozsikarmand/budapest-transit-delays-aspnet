using Kfg.Core.Data;
using Kfg.Core.Jobs;
using Kfg.Core.Time;

namespace Kfg.Worker;

/// <summary>A scheduled job: name, when it is due (UTC minute), the body, and whether it may overlap.</summary>
public sealed record ScheduledJob(string Name, Func<DateTimeOffset, bool> IsDue, Func<KfgJobs, CancellationToken, Task<string>> Run);

/// <summary>
/// Port of routes/console.php: runs every job at its minute, never overlapping itself, and skips all of them in
/// demo mode (checked at run time). KFG_GYUJTES_ENABLED=false turns the whole schedule off.
/// </summary>
public sealed partial class KfgScheduler(KfgJobs jobs, KfgConfig config, TimeProvider time, ILogger<KfgScheduler> logger)
    : BackgroundService
{
    private readonly Dictionary<string, SemaphoreSlim> running = [];

    public static IReadOnlyList<ScheduledJob> Jobs { get; } =
    [
        new("fetch-rt", _ => true, (j, ct) => j.FetchRtAsync(ct)),
        new("parse", _ => true, (j, _) => Task.FromResult(j.Parse())),
        new("watchdog", t => t.Minute % 3 == 0, (j, ct) => j.WatchdogAsync(ct)),
        new("fetch-static", t => AtBudapest(t, 3, 40), (j, ct) => j.FetchStaticAsync(ct)),
        new("build-metrics", t => t.Minute == 7, (j, ct) => j.BuildMetricsAsync(null, false, ct)),
        new("build-full", t => AtBudapest(t, 3, 30), (j, ct) => j.BuildMetricsAsync(null, true, ct)),
        new("fetch-weather", t => t.Minute == 0 && t.Hour % 6 == 0, (j, ct) => j.FetchWeatherAsync(3, ct)),
        new("probe-apis", t => t.Minute % 15 == 0, (j, ct) => j.ProbeApisAsync(ct)),
        new("digest", t => AtBudapest(t, 6, 45), (j, ct) => j.DigestAsync(ct)),
    ];

    private static bool AtBudapest(DateTimeOffset utc, int hour, int minute)
    {
        var local = BudapestClock.ToLocal(utc);
        return local.Hour == hour && local.Minute == minute;
    }

    public static bool CollectionEnabled() =>
        !string.Equals(Environment.GetEnvironmentVariable("KFG_GYUJTES_ENABLED"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Jobs due at this minute; empty in demo mode.</summary>
    public IEnumerable<ScheduledJob> DueJobs(DateTimeOffset minute) =>
        config.IsDemo() ? [] : Jobs.Where(j => j.IsDue(minute));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!CollectionEnabled())
        {
            LogDisabled(logger);
            return;
        }

        foreach (var j in Jobs)
        {
            running[j.Name] = new SemaphoreSlim(1, 1);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = time.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero).AddMinutes(1);
            await Task.Delay(next - now, time, stoppingToken).ConfigureAwait(false);

            List<ScheduledJob> due;
            try
            {
                due = DueJobs(next).ToList();
            }
            catch (Npgsql.NpgsqlException e)
            {
                LogFailed(logger, "schedule", e);
                continue;
            }

            foreach (var job in due)
            {
                _ = RunGuarded(job, stoppingToken);
            }
        }
    }

    private async Task RunGuarded(ScheduledJob job, CancellationToken ct)
    {
        var gate = running[job.Name];
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            LogSkippedOverlap(logger, job.Name);
            return;
        }

        try
        {
            // run off the timer thread: most job bodies are synchronous database work
            var result = await Task.Run(() => job.Run(jobs, ct), ct).ConfigureAwait(false);
            LogDone(logger, job.Name, result);
        }
#pragma warning disable CA1031 // one failing job must not stop the scheduler
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, job.Name, e);
        }
        finally
        {
            gate.Release();
        }
    }

    public override void Dispose()
    {
        foreach (var s in running.Values)
        {
            s.Dispose();
        }

        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Job}: {Result}")]
    private static partial void LogDone(ILogger logger, string job, string result);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Job} hiba")]
    private static partial void LogFailed(ILogger logger, string job, Exception e);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Job}: az elozo futas meg tart, kihagyva")]
    private static partial void LogSkippedOverlap(ILogger logger, string job);

    [LoggerMessage(Level = LogLevel.Information, Message = "KFG_GYUJTES_ENABLED=false: az utemezes ki van kapcsolva")]
    private static partial void LogDisabled(ILogger logger);
}
