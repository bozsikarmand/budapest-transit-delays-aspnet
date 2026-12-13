using Kfg.Core.Gtfs;
using Kfg.Tests.Support;

namespace Kfg.Tests.Unit;

/// <summary>Protobuf wire-format reader (port of tests/Unit/ProtobufReaderTest.php).</summary>
public class ProtobufReaderTest
{
    [Fact]
    public void Varint_reading()
    {
        var buf = Pb.Varint(300); // 0xAC 0x02
        var pos = 0;
        Assert.Equal(300, ProtobufReader.ReadVarint(buf, ref pos));
        Assert.Equal(2, pos);
    }

    [Fact]
    public void Negative_varint_two_complement()
    {
        // the feed sends negatives as 64-bit varints (10 bytes)
        var buf = Pb.Varint(-300);
        Assert.Equal(10, buf.Length);
        var pos = 0;
        Assert.Equal(-300, ProtobufReader.ReadVarint(buf, ref pos));
    }

    [Fact]
    public void Varint_overrun_throws()
    {
        Assert.Throws<ProtobufException>(() =>
        {
            var pos = 0;
            ProtobufReader.ReadVarint(new byte[] { 0x80 }, ref pos); // truncated varint
        });
    }

    [Fact]
    public void Fixed32_float()
    {
        var fields = ProtobufReader.ReadFields(Pb.F32(1, 47.4979f));
        Assert.Single(fields);
        Assert.Equal(47.4979, fields[0].Fixed!.Value, 0.0001);
    }

    [Fact]
    public void Fixed64_double()
    {
        var fields = ProtobufReader.ReadFields(Pb.F64(2, 19.040234567));
        Assert.Equal(19.040234567, fields[0].Fixed!.Value, 1e-9);
    }

    [Fact]
    public void Length_delimited_and_nested()
    {
        var fields = ProtobufReader.ReadFields(Pb.L(5, Pb.V(1, 42)));
        Assert.Equal(5, fields[0].Number);

        var inner = ProtobufReader.ReadFields(fields[0].Bytes!.Value);
        Assert.Equal(1, inner[0].Number);
        Assert.Equal(42, inner[0].Varint);
    }

    [Fact]
    public void Truncated_length_field_throws() =>
        Assert.Throws<ProtobufException>(() => ProtobufReader.ReadFields(Pb.Cat(Pb.Tag(1, 2), Pb.Varint(10), Pb.Bytes("ro")))); // 2 bytes instead of 10

    [Fact]
    public void Unknown_wire_type_throws() =>
        Assert.Throws<ProtobufException>(() => ProtobufReader.ReadFields(Pb.Tag(1, 3))); // groups are not supported

    [Fact]
    public void Zero_tag_stops_parsing()
    {
        var fields = ProtobufReader.ReadFields(Pb.Cat(Pb.V(1, 7), [0x00]));
        Assert.Single(fields);
    }
}
