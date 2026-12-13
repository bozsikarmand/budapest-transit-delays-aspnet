using System.Buffers.Binary;
using System.Text;

namespace Kfg.Tests.Support;

/// <summary>TripDescriptor fields in the PHP positional order: trip_id, route_id, direction_id, start_date.</summary>
public sealed record PbTrip(string TripId, string? RouteId = null, int? DirectionId = null, string? StartDate = null);

/// <summary>
/// Mini protobuf ENCODER for the tests (port of tests/Support/Pb.php): builds GTFS-RT
/// payloads by hand to exercise the decoder and the parser.
/// </summary>
public static class Pb
{
    public static byte[] Cat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var o = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, o);
            o += p.Length;
        }

        return result;
    }

    public static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>Varint; negative values are 64-bit two's complement (10 bytes, last byte 0x01).</summary>
    public static byte[] Varint(long v)
    {
        var u = unchecked((ulong)v);
        var out_ = new List<byte>();
        do
        {
            var b = (byte)(u & 0x7F);
            u >>= 7;
            if (u != 0)
            {
                b |= 0x80;
            }

            out_.Add(b);
        }
        while (u != 0);

        return [.. out_];
    }

    public static byte[] Tag(int field, int wire) => Varint(((long)field << 3) | (long)wire);

    /// <summary>Varint field (wire 0).</summary>
    public static byte[] V(int field, long value) => Cat(Tag(field, 0), Varint(value));

    /// <summary>Length-delimited field (wire 2): string or nested message.</summary>
    public static byte[] L(int field, byte[] bytes) => Cat(Tag(field, 2), Varint(bytes.Length), bytes);

    public static byte[] L(int field, string s) => L(field, Bytes(s));

    /// <summary>fixed32 (wire 5) - float.</summary>
    public static byte[] F32(int field, float value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(b, value);
        return Cat(Tag(field, 5), b);
    }

    /// <summary>fixed64 (wire 1) - double.</summary>
    public static byte[] F64(int field, double value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(b, value);
        return Cat(Tag(field, 1), b);
    }

    // ----- GTFS-RT building blocks -----

    public static byte[] Header(long ts, string version = "2.0") => Cat(L(1, version), V(3, ts));

    public static byte[] TripDescriptor(PbTrip t)
    {
        var parts = new List<byte[]> { L(1, t.TripId) };
        if (t.StartDate is not null)
        {
            parts.Add(L(3, t.StartDate));
        }

        if (t.RouteId is not null)
        {
            parts.Add(L(5, t.RouteId));
        }

        if (t.DirectionId is not null)
        {
            parts.Add(V(6, t.DirectionId.Value));
        }

        return Cat([.. parts]);
    }

    public static byte[] StopTimeEvent(long time, long? delay = null) =>
        delay is null ? V(2, time) : Cat(V(1, delay.Value), V(2, time));

    public static byte[] StopTimeUpdate(int stopSeq, string stopId, long? arrTime, long? depTime, long? schedDepTime = null)
    {
        var parts = new List<byte[]> { V(1, stopSeq) };
        if (arrTime is not null)
        {
            parts.Add(L(2, StopTimeEvent(arrTime.Value)));
        }

        if (depTime is not null)
        {
            parts.Add(L(3, StopTimeEvent(depTime.Value)));
        }

        parts.Add(L(4, stopId));
        if (schedDepTime is not null)
        {
            // realcity extension (field 1006): scheduled_departure = 2
            parts.Add(L(1006, L(2, StopTimeEvent(schedDepTime.Value))));
        }

        return Cat([.. parts]);
    }

    public static byte[] TripUpdate(string entityId, PbTrip trip, IEnumerable<byte[]>? stus = null, long? timestamp = null, string? vehicleId = null)
    {
        var parts = new List<byte[]> { L(1, TripDescriptor(trip)) };
        foreach (var stu in stus ?? [])
        {
            parts.Add(L(2, stu));
        }

        if (vehicleId is not null)
        {
            parts.Add(L(3, L(1, vehicleId))); // VehicleDescriptor: id=1
        }

        if (timestamp is not null)
        {
            parts.Add(V(4, timestamp.Value));
        }

        return Cat(L(1, entityId), L(3, Cat([.. parts])));
    }

    public static byte[] VehiclePosition(string entityId, string vehicleId, float lat, float lon, int? status = 1, string? stopId = null,
        PbTrip? trip = null, long? timestamp = null)
    {
        var parts = new List<byte[]>();
        if (trip is not null)
        {
            parts.Add(L(1, TripDescriptor(trip)));
        }

        parts.Add(L(2, Cat(F32(1, lat), F32(2, lon), F32(3, 90.0f))));
        if (status is not null)
        {
            parts.Add(V(4, status.Value));
        }

        if (timestamp is not null)
        {
            parts.Add(V(5, timestamp.Value));
        }

        if (stopId is not null)
        {
            parts.Add(L(7, stopId));
        }

        parts.Add(L(8, L(1, vehicleId)));
        return Cat(L(1, entityId), L(4, Cat([.. parts])));
    }

    public static byte[] Alert(string entityId, string header, string? routeId = null)
    {
        var alert = L(10, L(1, L(1, header))); // header_text -> translation -> text
        if (routeId is not null)
        {
            alert = Cat(L(5, L(2, routeId)), alert); // informed_entity -> route_id
        }

        return Cat(L(1, entityId), L(5, alert));
    }

    public static byte[] Feed(long ts, params byte[][] entities) =>
        Cat([L(1, Header(ts)), .. entities.Select(e => L(2, e))]);
}
