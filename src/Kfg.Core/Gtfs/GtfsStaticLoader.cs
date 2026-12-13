using System.Globalization;
using System.IO.Compression;
using System.Text;
using Dapper;
using Kfg.Core.Data;
using Npgsql;
using NpgsqlTypes;

namespace Kfg.Core.Gtfs;

/// <summary>
/// Static GTFS zip loader (port of the Laravel GtfsStaticLoader).
/// One transaction: readers see the old timetable until commit (MVCC).
/// BKK column orders (0-based):
///  routes: 0=agency_id 1=route_id 2=short_name 3=long_name 4=route_type;
///  trips: 0=route_id 1=trip_id 2=service_id 3=headsign 4=direction_id 6=shape_id;
///  stops: 0=stop_id 1=name 2=lat 3=lon; stop_times: 0=trip_id 1=stop_id 2=arr 3=dep 4=seq;
///  calendar: 0=service_id 1..7=mon..sun 8=start 9=end; calendar_dates: 0=service_id 1=date 2=exception_type.
/// </summary>
public sealed class GtfsStaticLoader(KfgDb db, TimeProvider time, IScheduledAggregateBuilder? scheduledBuilder = null)
{
    private static readonly string[] AllFiles =
        ["routes.txt", "trips.txt", "stops.txt", "stop_times.txt", "calendar.txt", "calendar_dates.txt", "feed_info.txt"];

    private static readonly string[] RequiredFiles = ["routes.txt", "trips.txt", "stops.txt", "stop_times.txt"];

    public void LoadFromRaw(long rawId)
    {
        using var conn = db.Open();
        var raw = conn.QuerySingleOrDefault<(string Status, byte[]? Payload)>(
            "select parse_status, payload from kfg_rt_raw where raw_id = @rawId", new { rawId });
        if (raw.Status != "NEW")
        {
            return;
        }

        try
        {
            var files = ExtractFiles(raw.Payload ?? []);
            var feedVersion = files.TryGetValue("feed_info.txt", out var fi) ? FeedVersion(fi) : null;

            int nStopTimes;
            using (var tx = conn.BeginTransaction())
            {
                ReplaceBaseTables(conn, tx, files);
                ResolveChosenRoutes(conn, tx);
                nStopTimes = LoadStopTimesFiltered(conn, tx, files["stop_times.txt"]);
                tx.Commit();
            }

            var routes = conn.ExecuteScalar<long>("select count(*) from kfg_st_route");
            var trips = conn.ExecuteScalar<long>("select count(*) from kfg_st_trip");
            var stops = conn.ExecuteScalar<long>("select count(*) from kfg_st_stop");
            conn.Execute(
                "insert into kfg_gtfs_load (raw_id, loaded_at, feed_version) values (@rawId, @now, @feedVersion)",
                new { rawId, now = time.GetUtcNow(), feedVersion = Cut(feedVersion, 64) });

            try
            {
                scheduledBuilder?.BuildScheduled();
            }
#pragma warning disable CA1031 // the load must not fail because of the aggregate; build-full rebuilds it at night
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            conn.Execute(
                "update kfg_rt_raw set parse_status = 'OK', parsed_at = @now, entities_count = @total, error_msg = @msg where raw_id = @rawId",
                new
                {
                    now = time.GetUtcNow(),
                    total = (int)(routes + trips + stops + nStopTimes),
                    msg = $"routes:{routes} trips:{trips} stops:{stops} stop_times:{nStopTimes}",
                    rawId,
                });
        }
        catch (Exception e) when (e is InvalidDataException or NpgsqlException or InvalidOperationException)
        {
            conn.Execute(
                "update kfg_rt_raw set parse_status = 'ERROR', parsed_at = @now, error_msg = @msg where raw_id = @rawId and parse_status = 'NEW'",
                new { now = time.GetUtcNow(), msg = Cut("GTFS betoltesi hiba: " + e.Message, 4000), rawId });
        }
    }

    public static Dictionary<string, string> ExtractFiles(byte[] zipPayload)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var zip = new ZipArchive(new MemoryStream(zipPayload), ZipArchiveMode.Read);
            foreach (var name in AllFiles)
            {
                var entry = zip.GetEntry(name);
                if (entry is null)
                {
                    continue;
                }

                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                files[name] = reader.ReadToEnd();
            }
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException("A GTFS zip nem nyithato meg", e);
        }

        foreach (var required in RequiredFiles)
        {
            if (!files.ContainsKey(required))
            {
                throw new InvalidDataException($"A GTFS zipbol hianyzik: {required}");
            }
        }

        return files;
    }

    /// <summary>The 7th field of the first data row of feed_info.txt is feed_version.</summary>
    private static string? FeedVersion(string content)
    {
        var lines = content.Split('\n');
        if (lines.Length < 2)
        {
            return null;
        }

        var f = ParseCsvLine(lines[1].TrimEnd('\r'));
        return f.Count > 6 ? f[6] : null;
    }

    /// <summary>Quote-aware CSV split ("" escape).</summary>
    public static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var buf = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        buf.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    buf.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(buf.ToString());
                buf.Clear();
            }
            else
            {
                buf.Append(ch);
            }
        }

        fields.Add(buf.ToString());
        return fields;
    }

    /// <summary>GTFS "HH:MM:SS" to seconds from service-day midnight; may exceed 86400.</summary>
    public static int? GtfsTimeToSecs(string? t)
    {
        if (t is null)
        {
            return null;
        }

        var p = t.Split(':');
        if (p.Length != 3 || p[0].Length is < 1 or > 3 || p[1].Length != 2 || p[2].Length != 2
            || !p.All(x => x.All(char.IsAsciiDigit)))
        {
            return null;
        }

        return (int.Parse(p[0], CultureInfo.InvariantCulture) * 3600)
               + (int.Parse(p[1], CultureInfo.InvariantCulture) * 60)
               + int.Parse(p[2], CultureInfo.InvariantCulture);
    }

    private static decimal? ToDec(string? v)
    {
        if (string.IsNullOrWhiteSpace(v))
        {
            return null;
        }

        return decimal.TryParse(v.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? Math.Round(d, 6)
            : null;
    }

    private static int? ToInt(string? v)
    {
        v = v?.Trim();
        if (string.IsNullOrEmpty(v))
        {
            return null;
        }

        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
        {
            return i;
        }

        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && Math.Abs(d) < int.MaxValue
            ? (int)d
            : null;
    }

    private static string? At(List<string> f, int i) => i < f.Count ? f[i] : null;

    private static string? Cut(string? s, int max) => s is null ? null : (s.Length > max ? s[..max] : s);

    /// <summary>Data rows: header skipped, \r trimmed, empty lines skipped.</summary>
    private static IEnumerable<List<string>> CsvRows(string content)
    {
        using var reader = new StringReader(content);
        var first = true;
        while (reader.ReadLine() is { } line)
        {
            if (first)
            {
                first = false;
                continue;
            }

            if (line.Length > 0)
            {
                yield return ParseCsvLine(line);
            }
        }
    }

    private static void ReplaceBaseTables(NpgsqlConnection conn, NpgsqlTransaction tx, Dictionary<string, string> files)
    {
        conn.Execute(
            "delete from kfg_st_stop_time; delete from kfg_st_trip; delete from kfg_st_stop; delete from kfg_st_route; delete from kfg_st_calendar_dates; delete from kfg_st_calendar;",
            transaction: tx);

        // Upsert semantics on an emptied table = last row per key wins; then binary COPY.
        var routes = new Dictionary<string, object?[]>();
        foreach (var f in CsvRows(files["routes.txt"]))
        {
            var id = At(f, 1);
            if (id is null)
            {
                continue;
            }

            routes[id] = [id, At(f, 0), Cut(At(f, 2), 16), Cut(At(f, 3), 200), ToInt(At(f, 4))];
        }

        Copy(conn, "kfg_st_route (route_id, agency_id, route_short_name, route_long_name, route_type)",
            [NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Integer], routes.Values);

        var trips = new Dictionary<string, object?[]>();
        foreach (var f in CsvRows(files["trips.txt"]))
        {
            var id = At(f, 1);
            if (string.IsNullOrEmpty(id) || id == "0")
            {
                continue;
            }

            trips[id] = [id, At(f, 0) ?? "", At(f, 2) ?? "", Cut(At(f, 3), 200), ToInt(At(f, 4)), At(f, 6)];
        }

        Copy(conn, "kfg_st_trip (trip_id, route_id, service_id, trip_headsign, direction_id, shape_id)",
            [NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Integer, NpgsqlDbType.Varchar],
            trips.Values);

        var stops = new Dictionary<string, object?[]>();
        foreach (var f in CsvRows(files["stops.txt"]))
        {
            var id = At(f, 0);
            if (string.IsNullOrEmpty(id) || id == "0")
            {
                continue;
            }

            stops[id] = [id, Cut(At(f, 1), 200), ToDec(At(f, 2)), ToDec(At(f, 3))];
        }

        Copy(conn, "kfg_st_stop (stop_id, stop_name, stop_lat, stop_lon)",
            [NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Numeric, NpgsqlDbType.Numeric], stops.Values);

        if (files.TryGetValue("calendar.txt", out var cal))
        {
            var rows = new Dictionary<string, object?[]>();
            foreach (var f in CsvRows(cal))
            {
                var id = At(f, 0);
                if (string.IsNullOrEmpty(id) || id == "0")
                {
                    continue;
                }

                rows[id] =
                [
                    id, ToInt(At(f, 1)), ToInt(At(f, 2)), ToInt(At(f, 3)), ToInt(At(f, 4)), ToInt(At(f, 5)), ToInt(At(f, 6)),
                    ToInt(At(f, 7)), At(f, 8), At(f, 9),
                ];
            }

            Copy(conn, "kfg_st_calendar (service_id, monday, tuesday, wednesday, thursday, friday, saturday, sunday, start_date, end_date)",
                [
                    NpgsqlDbType.Varchar, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer,
                    NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar,
                ],
                rows.Values);
        }

        if (files.TryGetValue("calendar_dates.txt", out var cd))
        {
            var rows = new Dictionary<(string, string), object?[]>();
            foreach (var f in CsvRows(cd))
            {
                var sid = At(f, 0);
                var date = At(f, 1);
                if (string.IsNullOrEmpty(sid) || sid == "0" || string.IsNullOrEmpty(date) || date == "0")
                {
                    continue;
                }

                rows[(sid, date)] = [sid, date, ToInt(At(f, 2)) ?? 0];
            }

            Copy(conn, "kfg_st_calendar_dates (service_id, date_str, exception_type)",
                [NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Integer], rows.Values);
        }
    }

    /// <summary>Chosen routes: per short name, the route with the most trips wins.</summary>
    private static void ResolveChosenRoutes(NpgsqlConnection conn, NpgsqlTransaction tx) =>
        conn.Execute(
            """
            update kfg_chosen_route c set route_id = b.route_id
            from (
              select distinct on (r.route_short_name) r.route_short_name, r.route_id
              from kfg_st_route r left join kfg_st_trip t on t.route_id = r.route_id
              group by r.route_short_name, r.route_id
              order by r.route_short_name, count(t.trip_id) desc
            ) b
            where c.route_short_name = b.route_short_name
            """,
            transaction: tx);

    /// <summary>
    /// stop_times filtered to the chosen routes' trips; prefix check before CSV parsing drops ~96%.
    /// Zero rows is an error ("no silent zero").
    /// </summary>
    private static int LoadStopTimesFiltered(NpgsqlConnection conn, NpgsqlTransaction tx, string content)
    {
        var trips = conn.Query<string>(
            "select t.trip_id from kfg_st_trip t join kfg_chosen_route c on c.route_id = t.route_id", transaction: tx).ToHashSet();

        var ok = 0;
        var rows = new Dictionary<(string, int), object?[]>();
        using (var reader = new StringReader(content))
        {
            var first = true;
            while (reader.ReadLine() is { } line)
            {
                if (first)
                {
                    first = false;
                    continue;
                }

                var comma = line.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0 || !trips.Contains(line[..comma]))
                {
                    continue;
                }

                var f = ParseCsvLine(line);
                var seq = ToInt(At(f, 4)) ?? 0;
                // insertOrIgnore: the first row per (trip_id, stop_sequence) wins
                rows.TryAdd((f[0], seq), [f[0], seq, At(f, 1) ?? "", Cut(At(f, 2), 8), Cut(At(f, 3), 8), GtfsTimeToSecs(At(f, 2)), GtfsTimeToSecs(At(f, 3))]);
                ok++;
            }
        }

        Copy(conn, "kfg_st_stop_time (trip_id, stop_sequence, stop_id, arrival_time, departure_time, arrival_secs, departure_secs)",
            [
                NpgsqlDbType.Varchar, NpgsqlDbType.Integer, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar,
                NpgsqlDbType.Integer, NpgsqlDbType.Integer,
            ],
            rows.Values);

        if (ok == 0)
        {
            throw new InvalidOperationException(
                "stop_times: egy sor sem illesztheto be (ures a szurt trip-halmaz vagy tomeges attrhiba)");
        }

        return ok;
    }

    private static void Copy(NpgsqlConnection conn, string target, NpgsqlDbType[] types, IEnumerable<object?[]> rows)
    {
        using var writer = conn.BeginBinaryImport($"copy {target} from stdin (format binary)");
        foreach (var row in rows)
        {
            writer.StartRow();
            for (var i = 0; i < types.Length; i++)
            {
                if (row[i] is null)
                {
                    writer.WriteNull();
                }
                else
                {
                    writer.Write(row[i]!, types[i]);
                }
            }
        }

        writer.Complete();
    }
}
