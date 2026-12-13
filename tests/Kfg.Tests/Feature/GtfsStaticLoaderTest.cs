using System.IO.Compression;
using System.Text;
using Kfg.Core.Feeds;
using Kfg.Core.Gtfs;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>
/// Static GTFS loader (port of tests/Feature/GtfsStaticLoaderTest.php): zip extraction, CSV order,
/// filtered stop_times, chosen-route resolution, "silent zero is forbidden" rule.
/// </summary>
public class GtfsStaticLoaderTest(PostgresFixture fixture) : DbTestBase(fixture)
{
    private static byte[] MakeZip(Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(content);
            }
        }

        return ms.ToArray();
    }

    private long InsertRawZip(byte[] payload) =>
        Scalar<long>(
            """
            insert into kfg_rt_raw (feed_type, fetched_at, http_status, payload, payload_bytes, parse_status)
            values (@t, @now, 200, @payload, @len, 'NEW') returning raw_id
            """,
            new { t = FeedTypes.GtfsZip, now = Now, payload, len = payload.Length });

    private static Dictionary<string, string> MiniGtfsFiles(string stopTimes) => new()
    {
        // BKK order: agency_id, route_id, short, long, type
        ["routes.txt"] = "agency_id,route_id,route_short_name,route_long_name,route_type\n"
                         + "BKK,R46,4-6,Szell Kalman - Moricz,0\n"
                         + "BKK,R1,1,Becsi ut - Etele,0\n"
                         + "BKK,R999,999,Nem valasztott,3\n",
        // BKK order: route_id, trip_id, service_id, headsign, direction, block, shape
        ["trips.txt"] = "route_id,trip_id,service_id,trip_headsign,direction_id,block_id,shape_id\n"
                        + "R46,T1,S1,Moricz,0,B1,SH1\n"
                        + "R46,T2,S1,Ujbuda,1,B1,SH1\n"
                        + "R1,T3,S1,Becsi,0,B2,SH2\n"
                        + "R999,T999,S1,Kulso,0,B9,SH9\n",
        ["stops.txt"] = "stop_id,stop_name,stop_lat,stop_lon\n"
                        + "S1,Szell Kalman ter,47.5077,19.0239\n"
                        + "S2,Margit hid,47.5147,19.0361\n",
        ["calendar_dates.txt"] = "service_id,date,exception_type\nS1,20261019,1\n",
        ["feed_info.txt"] = "feed_publisher_name,feed_publisher_url,feed_lang,feed_start_date,feed_end_date,feed_contact_email,feed_version\n"
                            + "BKK,https://bkk.hu,hu,20261001,20261231,,v2026.10\n",
        ["stop_times.txt"] = stopTimes,
    };

    [Fact]
    public void Full_load_with_filtered_stop_times()
    {
        // BKK order: trip_id, stop_id, arrival, departure, stop_sequence
        const string stopTimes = "trip_id,stop_id,arrival_time,departure_time,stop_sequence\n"
                                 + "T1,S1,08:00:00,08:00:30,1\n"
                                 + "T1,S2,08:02:00,08:02:30,2\n"
                                 + "T1,S1,25:30:00,25:30:30,3\n"   // >24h GTFS time (91800 s)
                                 + "T3,S1,09:00:00,09:00:30,1\n"   // route 1 (chosen)
                                 + "T999,S1,10:00:00,10:00:30,1\n" // route 999 (NOT chosen) - skipped
                                 + "T2,S1,08:10:00,08:10:30,1\n";

        var rawId = InsertRawZip(MakeZip(MiniGtfsFiles(stopTimes)));
        Get<GtfsStaticLoader>().LoadFromRaw(rawId);

        // the chosen routes' route_id got resolved
        Assert.Equal("R46", Scalar<string>("select route_id from kfg_chosen_route where route_short_name = '4-6'"));
        Assert.Equal("R1", Scalar<string>("select route_id from kfg_chosen_route where route_short_name = '1'"));

        // stop_times: only trips of chosen routes (T1: 3 + T2: 1 + T3: 1)
        Assert.Equal(5, Count("kfg_st_stop_time"));
        Assert.Equal(0, Count("kfg_st_stop_time", "trip_id = 'T999'"));

        // a >24h time is right in seconds too
        Assert.Equal(25 * 3600 + 30 * 60, Scalar<int>("select arrival_secs from kfg_st_stop_time where trip_id = 'T1' and stop_sequence = 3"));

        // gtfs_load log + raw status
        Assert.Equal("v2026.10", Scalar<string>("select feed_version from kfg_gtfs_load"));
        Assert.Equal("OK", Scalar<string>("select parse_status from kfg_rt_raw where raw_id = @rawId", new { rawId }));
    }

    [Fact]
    public void Gtfs_time_to_secs_edge_cases()
    {
        Assert.Equal(91800, GtfsStaticLoader.GtfsTimeToSecs("25:30:00"));
        Assert.Equal(0, GtfsStaticLoader.GtfsTimeToSecs("00:00:00"));
        Assert.Equal(86399, GtfsStaticLoader.GtfsTimeToSecs("23:59:59"));
        Assert.Null(GtfsStaticLoader.GtfsTimeToSecs("nem-ido"));
        Assert.Null(GtfsStaticLoader.GtfsTimeToSecs(null));
    }

    [Fact]
    public void Csv_parser_handles_quotes_and_accents() =>
        Assert.Equal(
            ["a", "idezojel, belul", "dupla \"idezet\"", "Széll Kálmán tér"],
            GtfsStaticLoader.ParseCsvLine("a,\"idezojel, belul\",\"dupla \"\"idezet\"\"\",Széll Kálmán tér"));

    [Fact]
    public void Silent_zero_is_an_error()
    {
        // stop_times that match nothing at all (the filtered set is empty)
        const string stopTimes = "trip_id,stop_id,arrival_time,departure_time,stop_sequence\nTX,S1,08:00:00,08:00:30,1\n";

        var rawId = InsertRawZip(MakeZip(MiniGtfsFiles(stopTimes)));
        Get<GtfsStaticLoader>().LoadFromRaw(rawId);

        // a silent zero is forbidden: the raw row is ERROR (not OK)
        var raw = Query<(string Status, string? Error)>("select parse_status, error_msg from kfg_rt_raw where raw_id = @rawId", new { rawId })[0];
        Assert.Equal("ERROR", raw.Status);
        Assert.Contains("stop_times", raw.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Reload_replaces_old_data()
    {
        const string stopTimes = "trip_id,stop_id,arrival_time,departure_time,stop_sequence\nT1,S1,08:00:00,08:00:30,1\n";

        InsertRawZip(MakeZip(MiniGtfsFiles(stopTimes)));
        Get<GtfsStaticLoader>().LoadFromRaw(Scalar<long>("select max(raw_id) from kfg_rt_raw"));

        // second load with the same content: the old data is deleted (no duplication)
        InsertRawZip(MakeZip(MiniGtfsFiles(stopTimes)));
        Get<GtfsStaticLoader>().LoadFromRaw(Scalar<long>("select max(raw_id) from kfg_rt_raw"));

        Assert.Equal(3, Count("kfg_st_route"));
        Assert.Equal(1, Count("kfg_st_stop_time"));
    }
}
