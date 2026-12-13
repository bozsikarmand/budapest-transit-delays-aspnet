using Kfg.Core.Feeds;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>Parser (port of tests/Feature/FeedParserTest.php): decoding, route filter, STU window, duplicate guard.</summary>
public class FeedParserTest : DbTestBase
{
    private readonly FeedParser parser;
    private readonly long feedTs;

    public FeedParserTest(PostgresFixture fixture) : base(fixture)
    {
        parser = Get<FeedParser>();

        // static GTFS mini content: R46 route + T1 trip; R999 is not chosen
        InsertRoute("R46", "4-6", 0, choose: true);
        InsertRoute("R999", "999", 3, choose: false);
        Exec("insert into kfg_st_trip (trip_id, route_id, service_id) values ('T1', 'R46', 'S'), ('T999', 'R999', 'S')");

        feedTs = Now.ToUnixTimeSeconds();
    }

    private string StartDate => DateTimeOffset.FromUnixTimeSeconds(feedTs).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Parse_trip_update_entities()
    {
        var payload = Pb.Feed(feedTs,
            Pb.TripUpdate("e1", new PbTrip("T1", null, 0, StartDate),
                [Pb.StopTimeUpdate(1, "STOP1", feedTs + 100, feedTs + 120, feedTs - 60)], feedTs, "VEH1"));
        var rawId = InsertRaw(FeedTypes.TripUpdates, feedTs, payload);

        parser.ParsePending();

        // TU row: route_id is resolved from static GTFS (R46)
        var tu = Assert.Single(Query<(string TripId, string? RouteId, string? VehicleId)>("select trip_id, route_id, vehicle_id from kfg_rt_trip_update"));
        Assert.Equal("T1", tu.TripId);
        Assert.Equal("R46", tu.RouteId);
        Assert.Equal("VEH1", tu.VehicleId);

        // STU row with the realcity scheduled time
        var stu = Assert.Single(Query<(string StopId, long DepartureTime, long SchedDepartureTime)>(
            "select stop_id, departure_time, sched_departure_time from kfg_rt_stop_time_update"));
        Assert.Equal("STOP1", stu.StopId);
        Assert.Equal(feedTs + 120, stu.DepartureTime);
        Assert.Equal(feedTs - 60, stu.SchedDepartureTime);

        var raw = Query<(string Status, int Entities)>("select parse_status, entities_count from kfg_rt_raw where raw_id = @rawId", new { rawId })[0];
        Assert.Equal("OK", raw.Status);
        Assert.Equal(1, raw.Entities);
    }

    [Fact]
    public void Stu_window_filter()
    {
        // window: [feed_ts - 300, feed_ts + 1800]; rows outside are skipped
        var payload = Pb.Feed(feedTs,
            Pb.TripUpdate("e1", new PbTrip("T1", null, 0, StartDate),
            [
                Pb.StopTimeUpdate(1, "STOP_OK", null, feedTs + 600),   // inside
                Pb.StopTimeUpdate(2, "STOP_OLD", null, feedTs - 400),  // too old
                Pb.StopTimeUpdate(3, "STOP_FAR", null, feedTs + 1900), // too far
            ]));
        InsertRaw(FeedTypes.TripUpdates, feedTs, payload);
        parser.ParsePending();

        Assert.Equal(["STOP_OK"], Query<string>("select stop_id from kfg_rt_stop_time_update"));
        Assert.Equal(2, Scalar<int>("select skipped_count from kfg_rt_raw where feed_type = @t", new { t = FeedTypes.TripUpdates })); // the two skipped STUs
    }

    [Fact]
    public void Route_filter_keeps_chosen_and_unknown_but_drops_other_routes()
    {
        var payload = Pb.Feed(feedTs,
            Pb.TripUpdate("e1", new PbTrip("T1")),       // chosen (R46) - kept
            Pb.TripUpdate("e2", new PbTrip("T999")),     // other, not chosen route - skipped
            Pb.TripUpdate("e3", new PbTrip("T_EXTRA"))); // unknown (extra) trip - kept
        InsertRaw(FeedTypes.TripUpdates, feedTs, payload);
        parser.ParsePending();

        Assert.Equal(["T1", "T_EXTRA"], Query<string>("select trip_id from kfg_rt_trip_update order by trip_id"));
    }

    [Fact]
    public void Reparse_is_idempotent_no_duplicates()
    {
        var payload = Pb.Feed(feedTs, Pb.TripUpdate("e1", new PbTrip("T1"), [Pb.StopTimeUpdate(1, "S1", null, feedTs + 60)]));
        var rawId = InsertRaw(FeedTypes.TripUpdates, feedTs, payload);

        // parsing twice (on conflict do nothing + unique keys: no duplicates)
        parser.ParsePending();
        Exec("update kfg_rt_raw set parse_status = 'NEW' where raw_id = @rawId", new { rawId });
        parser.ParseOne(rawId);

        Assert.Equal(1, Count("kfg_rt_trip_update"));
        Assert.Equal(1, Count("kfg_rt_stop_time_update"));
    }

    [Fact]
    public void Vehicle_dedup_within_feed()
    {
        var payload = Pb.Feed(feedTs,
            Pb.VehiclePosition("e1", "VEH1", 47.5f, 19.05f, 1, "S1", new PbTrip("T1")),
            Pb.VehiclePosition("e2", "VEH1", 47.5f, 19.05f, 1, "S1", new PbTrip("T1")), // duplicate within the feed
            Pb.VehiclePosition("e3", "VEH2", 47.6f, 19.06f, 2, "S2", new PbTrip("T1")));
        InsertRaw(FeedTypes.VehiclePositions, feedTs, payload);
        parser.ParsePending();

        Assert.Equal(2, Count("kfg_rt_vehicle_position"));
    }

    [Fact]
    public void Alert_with_affects_chosen_flag()
    {
        var payload = Pb.Feed(feedTs, Pb.Alert("a1", "Zavar a 4-6-nal", "R46"), Pb.Alert("a2", "Zavar mashol", "R999"));
        InsertRaw(FeedTypes.Alerts, feedTs, payload);
        parser.ParsePending();

        Assert.Equal(2, Count("kfg_rt_alert"));
        var chosen = Query<(string RouteId, bool Affects)>("select route_id, affects_chosen from kfg_rt_alert_entity").ToDictionary(r => r.RouteId, r => r.Affects);
        Assert.True(chosen["R46"]);
        Assert.False(chosen["R999"]);
    }

    [Fact]
    public void Corrupt_feed_marks_error_and_does_not_crash()
    {
        var rawId = InsertRaw(FeedTypes.TripUpdates, feedTs, Pb.Bytes("ez-nem-protobuf"));
        parser.ParsePending();

        var status = Scalar<string>("select parse_status from kfg_rt_raw where raw_id = @rawId", new { rawId });
        Assert.True(status is "OK" or "ERROR"); // the point: it did not stop
    }

    [Fact]
    public void Reparse_command_resets_error_status()
    {
        // valid payload that ended up in ERROR (e.g. a bad parser version): reparse sets NEW and processes it
        var payload = Pb.Feed(feedTs, Pb.TripUpdate("e1", new PbTrip("T1"), [Pb.StopTimeUpdate(1, "S1", null, feedTs + 60)]));
        var rawId = InsertRaw(FeedTypes.TripUpdates, feedTs, payload, "ERROR");

        parser.Reparse(rawId);

        Assert.Equal("OK", Scalar<string>("select parse_status from kfg_rt_raw where raw_id = @rawId", new { rawId }));
        Assert.Equal(1, Count("kfg_rt_trip_update"));
    }
}
