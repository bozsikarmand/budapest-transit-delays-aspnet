using Dapper;
using Kfg.Core.Data;
using Kfg.Core.Time;

namespace Kfg.Core.Metrics;

public sealed record Uptime(
    DateTimeOffset? RunStart, DateTimeOffset? RunStartLocal, int Nap, int Ora, int Perc, int Mp, int Ezredmp, string Szoveg, double ElteltMp);

/// <summary>
/// Continuity proof (kfg_vw_uptime): start and length of the current uninterrupted recording run.
/// A break is a gap above 5 minutes between successful (HTTP 200) TRIP_UPDATES/VEHICLE_POSITIONS fetches.
/// </summary>
public sealed class UptimeService(KfgDb db, TimeProvider time)
{
    public const int GapSeconds = 300;

    public Uptime Current()
    {
        var start = RunStart();
        return start is null
            ? new Uptime(null, null, 0, 0, 0, 0, 0, "Még nincs sikeres rögzítés", 0)
            : Describe(start.Value, time.GetUtcNow());
    }

    public DateTimeOffset? RunStart()
    {
        using var conn = db.Open();
        var afterGap = conn.ExecuteScalar<DateTimeOffset?>(
            """
            with s as (
              select fetched_at, lag(fetched_at) over (order by fetched_at) as prev
              from kfg_rt_raw
              where http_status = 200 and feed_type in ('TRIP_UPDATES', 'VEHICLE_POSITIONS')
            )
            select max(fetched_at) from s
            where prev is not null and extract(epoch from fetched_at) - extract(epoch from prev) > @gap
            """,
            new { gap = GapSeconds });

        // never had a gap: running since the first successful fetch
        return afterGap ?? conn.ExecuteScalar<DateTimeOffset?>(
            "select min(fetched_at) from kfg_rt_raw where http_status = 200 and feed_type in ('TRIP_UPDATES', 'VEHICLE_POSITIONS')");
    }

    /// <summary>Elapsed time split into days/hours/minutes/seconds/milliseconds (the view's columns).</summary>
    public static Uptime Describe(DateTimeOffset runStartUtc, DateTimeOffset now)
    {
        var eltelt = (now - runStartUtc).TotalSeconds;
        var nap = (int)Math.Floor(eltelt / 86400);
        var ora = (int)Math.Floor((eltelt - (nap * 86400.0)) / 3600);
        var perc = (int)Math.Floor((eltelt - (nap * 86400.0) - (ora * 3600.0)) / 60);
        var mpFloat = eltelt - (nap * 86400.0) - (ora * 3600.0) - (perc * 60.0);
        var mp = (int)Math.Floor(mpFloat);
        var ezred = (int)Math.Round((mpFloat - mp) * 1000, MidpointRounding.AwayFromZero);
        var szoveg = (nap > 0 ? $"{nap} nap " : "") + $"{ora} óra {perc} perc {mp} mp {ezred} ezredmp";
        return new Uptime(runStartUtc, BudapestClock.ToLocal(runStartUtc), nap, ora, perc, mp, ezred, szoveg, eltelt);
    }
}
