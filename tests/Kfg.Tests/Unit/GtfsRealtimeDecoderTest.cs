using Kfg.Core.Gtfs;
using Kfg.Tests.Support;

namespace Kfg.Tests.Unit;

/// <summary>GTFS-RT decoder (port of tests/Unit/GtfsRealtimeDecoderTest.php).</summary>
public class GtfsRealtimeDecoderTest
{
    [Fact]
    public void Feed_header_timestamp() =>
        Assert.Equal(1760000000, GtfsRealtimeDecoder.ExtractFeedTimestamp(Pb.Feed(1760000000)));

    [Fact]
    public void Missing_header_throws() =>
        Assert.Throws<ProtobufException>(() => GtfsRealtimeDecoder.DecodeFeed(Pb.L(2, "x"))); // entity without header

    [Fact]
    public void Trip_update_with_realcity_extension()
    {
        var feed = Pb.Feed(1760000000,
            Pb.TripUpdate("e1", new PbTrip("T1", "R1", 0, "20261019"),
            [
                // stop_seq=5, stop=S1, estimated departure 1760000600, scheduled 1760000300 (realcity ext)
                Pb.StopTimeUpdate(5, "S1", 1760000590, 1760000600, 1760000300),
            ], 1760000001, "VEH1"));

        var decoded = GtfsRealtimeDecoder.DecodeFeed(feed);

        Assert.Equal("2.0", decoded.Header.Version);
        Assert.Equal(1760000000, decoded.Header.Timestamp);
        Assert.Single(decoded.Entities);

        var tu = decoded.Entities[0].TripUpdate!;
        Assert.Equal("T1", tu.Trip!.TripId);
        Assert.Equal("R1", tu.Trip.RouteId);
        Assert.Equal("VEH1", tu.Vehicle!.Id);
        Assert.Equal(1760000001, tu.Timestamp);

        var stu = tu.StopTimeUpdates[0];
        Assert.Equal(5, stu.StopSequence);
        Assert.Equal("S1", stu.StopId);
        Assert.Equal(1760000600, stu.Departure!.Time);
        Assert.Equal(1760000590, stu.Arrival!.Time);
        // the scheduled time from the realcity extension
        Assert.Equal(1760000300, stu.SchedDepartureTime);
    }

    [Fact]
    public void Vehicle_position_defaults_and_position()
    {
        var feed = Pb.Feed(1760000000,
            Pb.VehiclePosition("e1", "V9", 47.5f, 19.05f, null, "S2", new PbTrip("T2", "R2"), 1760000050));

        var vp = GtfsRealtimeDecoder.DecodeFeed(feed).Entities[0].Vehicle!;

        Assert.Equal("V9", vp.Vehicle!.Id);
        // current_status default: 0 = INCOMING_AT
        Assert.Equal(0, vp.CurrentStatus);
        Assert.Equal("S2", vp.StopId);
        Assert.Equal(47.5, vp.Position!.Latitude!.Value, 0.0001);
        Assert.Equal(19.05, vp.Position.Longitude!.Value, 0.0001);
        Assert.Equal(1760000050, vp.Timestamp);
    }

    [Fact]
    public void Alert_with_translation_and_informed_entity()
    {
        var feed = Pb.Feed(1760000000, Pb.Alert("a1", "Forgalmi zavar a 4-6 villamosnal", "R46"));

        var alert = GtfsRealtimeDecoder.DecodeFeed(feed).Entities[0].Alert!;

        Assert.Equal("Forgalmi zavar a 4-6 villamosnal", alert.HeaderText);
        Assert.Equal("R46", alert.InformedEntities[0].RouteId);
    }

    [Fact]
    public void Corrupt_entity_bubbles_up_to_parser() =>
        // broken nested message: the decoder throws, the parser swallows it at entity level
        Assert.Throws<ProtobufException>(() => GtfsRealtimeDecoder.DecodeFeed(
            Pb.Cat(Pb.L(1, Pb.Header(1)), Pb.L(2, Pb.Cat(Pb.Tag(3, 2), Pb.Varint(50), Pb.Bytes("felenyilo"))))));
}
