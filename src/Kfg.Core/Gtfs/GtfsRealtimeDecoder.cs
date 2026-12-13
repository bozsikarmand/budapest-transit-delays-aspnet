using System.Text;

namespace Kfg.Core.Gtfs;

/// <summary>
/// GTFS-Realtime decoder by field number (port of the Laravel GtfsRealtimeDecoder).
/// Reads BKK's extension 1006 on StopTimeUpdate: {1: scheduled arrival, 2: scheduled departure}.
/// </summary>
public static class GtfsRealtimeDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static FeedMessage DecodeFeed(ReadOnlyMemory<byte> payload)
    {
        var top = ProtobufReader.ReadFields(payload);
        var headerBytes = Blob(top, 1) ?? throw new ProtobufException("GTFS-RT: hianyzik a FeedHeader (mezo 1)");
        var header = DecodeHeader(headerBytes);
        var entities = new List<FeedEntity>();
        var count = Count(top, 2);
        for (var i = 1; i <= count; i++)
        {
            var b = Blob(top, 2, i);
            if (b is null || b.Value.Length == 0)
            {
                continue;
            }

            entities.Add(DecodeEntity(b.Value));
        }

        return new FeedMessage(header, entities);
    }

    public static long? ExtractFeedTimestamp(ReadOnlyMemory<byte> payload)
    {
        try
        {
            var top = ProtobufReader.ReadFields(payload);
            return Blob(top, 1) is { } h ? Varint(ProtobufReader.ReadFields(h), 3) : null;
        }
        catch (ProtobufException)
        {
            return null;
        }
    }

    private static FeedHeader DecodeHeader(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new FeedHeader(Str(f, 1), Varint(f, 2), Varint(f, 3));
    }

    private static FeedEntity DecodeEntity(ReadOnlyMemory<byte> bytes)
    {
        var f = ProtobufReader.ReadFields(bytes);
        return new FeedEntity(
            Str(f, 1),
            Varint(f, 2) ?? 0,
            Blob(f, 3) is { } tu ? DecodeTripUpdate(tu) : null,
            Blob(f, 4) is { } vp ? DecodeVehiclePosition(vp) : null,
            Blob(f, 5) is { } al ? DecodeAlert(al) : null);
    }

    private static TripDescriptor DecodeTripDescriptor(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new TripDescriptor(Str(f, 1), Str(f, 2), Str(f, 3), Varint(f, 4), Str(f, 5), Varint(f, 6));
    }

    private static VehicleDescriptor DecodeVehicleDescriptor(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new VehicleDescriptor(Str(f, 1), Str(f, 2), Str(f, 3));
    }

    private static Position DecodePosition(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new Position(Fixed(f, 1), Fixed(f, 2), Fixed(f, 3), Fixed(f, 4));
    }

    private static StopTimeEvent DecodeStopTimeEvent(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new StopTimeEvent(Varint(f, 1), Varint(f, 2), Varint(f, 3));
    }

    private static StopTimeUpdate DecodeStopTimeUpdate(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        long? schedArr = null, schedDep = null;
        if (Blob(f, 1006) is { } extBytes)
        {
            var ext = ProtobufReader.ReadFields(extBytes);
            if (Blob(ext, 1) is { } sa)
            {
                schedArr = DecodeStopTimeEvent(sa).Time;
            }

            if (Blob(ext, 2) is { } sd)
            {
                schedDep = DecodeStopTimeEvent(sd).Time;
            }
        }

        return new StopTimeUpdate(
            Varint(f, 1),
            Blob(f, 2) is { } a ? DecodeStopTimeEvent(a) : null,
            Blob(f, 3) is { } d ? DecodeStopTimeEvent(d) : null,
            Str(f, 4),
            Varint(f, 5),
            schedArr,
            schedDep);
    }

    private static TripUpdate DecodeTripUpdate(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        var stus = new List<StopTimeUpdate>();
        var count = Count(f, 2);
        for (var i = 1; i <= count; i++)
        {
            if (Blob(f, 2, i) is { } s)
            {
                stus.Add(DecodeStopTimeUpdate(s));
            }
        }

        return new TripUpdate(
            Blob(f, 1) is { } t ? DecodeTripDescriptor(t) : null,
            Blob(f, 3) is { } v ? DecodeVehicleDescriptor(v) : null,
            Varint(f, 4),
            Varint(f, 5),
            stus);
    }

    private static VehiclePosition DecodeVehiclePosition(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        return new VehiclePosition(
            Blob(f, 1) is { } t ? DecodeTripDescriptor(t) : null,
            Blob(f, 2) is { } p ? DecodePosition(p) : null,
            Varint(f, 3),
            Varint(f, 4) ?? 0,
            Varint(f, 5),
            Varint(f, 6),
            Str(f, 7),
            Blob(f, 8) is { } v ? DecodeVehicleDescriptor(v) : null,
            Varint(f, 9));
    }

    private static Alert DecodeAlert(ReadOnlyMemory<byte> b)
    {
        var f = ProtobufReader.ReadFields(b);
        var periods = new List<TimeRange>();
        for (var i = 1; i <= Count(f, 1); i++)
        {
            if (Blob(f, 1, i) is { } tr)
            {
                var t = ProtobufReader.ReadFields(tr);
                periods.Add(new TimeRange(Varint(t, 1), Varint(t, 2)));
            }
        }

        var entities = new List<EntitySelector>();
        for (var i = 1; i <= Count(f, 5); i++)
        {
            if (Blob(f, 5, i) is not { } esBytes)
            {
                continue;
            }

            var es = ProtobufReader.ReadFields(esBytes);
            string? tripId = null;
            if (Blob(es, 4) is { } tb)
            {
                try
                {
                    tripId = DecodeTripDescriptor(tb).TripId;
                }
                catch (ProtobufException)
                {
                    // a broken trip selector is ignored, as in the Laravel version
                }
            }

            entities.Add(new EntitySelector(Str(es, 1), Str(es, 2), Varint(es, 3), tripId, Str(es, 5)));
        }

        return new Alert(
            periods,
            entities,
            Varint(f, 6),
            Varint(f, 7),
            Blob(f, 10) is { } h ? DecodeTranslatedString(h) : null,
            Blob(f, 11) is { } d ? DecodeTranslatedString(d) : null);
    }

    private static string? DecodeTranslatedString(ReadOnlyMemory<byte> b)
    {
        try
        {
            var f = ProtobufReader.ReadFields(b);
            for (var i = 1; i <= Count(f, 1); i++)
            {
                if (Blob(f, 1, i) is { } tb && Str(ProtobufReader.ReadFields(tb), 1) is { Length: > 0 } text)
                {
                    return text;
                }
            }
        }
        catch (ProtobufException)
        {
            // swallowed, as in the Laravel version
        }

        return null;
    }

    public static int Count(List<PbField> fields, int no) => fields.Count(f => f.Number == no);

    private static PbField? Nth(List<PbField> fields, int no, int occurrence)
    {
        var cnt = 0;
        foreach (var f in fields)
        {
            if (f.Number == no && ++cnt == occurrence)
            {
                return f;
            }
        }

        return null;
    }

    public static long? Varint(List<PbField> fields, int no, int occurrence = 1) => Nth(fields, no, occurrence)?.Varint;

    public static double? Fixed(List<PbField> fields, int no, int occurrence = 1) => Nth(fields, no, occurrence)?.Fixed;

    public static ReadOnlyMemory<byte>? Blob(List<PbField> fields, int no, int occurrence = 1) => Nth(fields, no, occurrence)?.Bytes;

    /// <summary>UTF-8 string; invalid sequences are replaced (PHP mb_convert_encoding behaviour).</summary>
    public static string? Str(List<PbField> fields, int no, int occurrence = 1)
    {
        if (Blob(fields, no, occurrence) is not { } b)
        {
            return null;
        }

        try
        {
            return StrictUtf8.GetString(b.Span);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(b.Span);
        }
    }
}
