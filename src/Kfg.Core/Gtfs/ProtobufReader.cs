using System.Buffers.Binary;

namespace Kfg.Core.Gtfs;

/// <summary>One decoded protobuf field. Exactly one of Varint, Fixed or Bytes is set, by wire type.</summary>
public readonly record struct PbField(int Number, int Wire, long? Varint, double? Fixed, ReadOnlyMemory<byte>? Bytes);

/// <summary>
/// Minimal protobuf wire-format reader (no schema, no library), a port of the
/// Laravel ProtobufReader so both implementations decode the BKK feeds the same way.
/// </summary>
public static class ProtobufReader
{
    public const int WireVarint = 0;
    public const int WireFixed64 = 1;
    public const int WireLength = 2;
    public const int WireFixed32 = 5;

    public static List<PbField> ReadFields(ReadOnlyMemory<byte> buffer)
    {
        var fields = new List<PbField>();
        var span = buffer.Span;
        var pos = 0;
        while (pos < span.Length)
        {
            var tag = ReadVarint(span, ref pos);
            if (tag == 0)
            {
                break; // a zero tag ends the message (padding)
            }

            var number = (int)((ulong)tag >> 3);
            var wire = (int)(tag & 0x07);
            switch (wire)
            {
                case WireVarint:
                    fields.Add(new PbField(number, wire, ReadVarint(span, ref pos), null, null));
                    break;
                case WireFixed64:
                    if (pos + 8 > span.Length)
                    {
                        throw new ProtobufException("Protobuf: fixed64 tulnyulik a bufferen");
                    }

                    fields.Add(new PbField(number, wire, null, BinaryPrimitives.ReadDoubleLittleEndian(span[pos..]), null));
                    pos += 8;
                    break;
                case WireLength:
                    var len = ReadVarint(span, ref pos);
                    if (len < 0 || pos + len > span.Length)
                    {
                        throw new ProtobufException($"Protobuf: a mezo ({number}) tulnyulik a bufferen");
                    }

                    fields.Add(new PbField(number, wire, null, null, buffer.Slice(pos, (int)len)));
                    pos += (int)len;
                    break;
                case WireFixed32:
                    if (pos + 4 > span.Length)
                    {
                        throw new ProtobufException("Protobuf: fixed32 tulnyulik a bufferen");
                    }

                    fields.Add(new PbField(number, wire, null, BinaryPrimitives.ReadSingleLittleEndian(span[pos..]), null));
                    pos += 4;
                    break;
                default:
                    throw new ProtobufException($"Protobuf: nem tamogatott wire type ({wire}) a {number}. mezoben");
            }
        }

        return fields;
    }

    /// <summary>Reads a 64-bit varint; bits above 64 are dropped (negative int64 values use 10 bytes).</summary>
    public static long ReadVarint(ReadOnlySpan<byte> span, ref int pos)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (pos >= span.Length)
            {
                throw new ProtobufException("Protobuf: varint tulnyulik a bufferen");
            }

            var b = span[pos++];
            if (shift < 64)
            {
                result |= (ulong)(b & 0x7F) << shift;
            }

            if ((b & 0x80) == 0)
            {
                break;
            }

            shift += 7;
            if (shift >= 70)
            {
                throw new ProtobufException("Protobuf: tul hosszu varint");
            }
        }

        return unchecked((long)result);
    }

    public static long ZigZag(long n) => (long)((ulong)n >> 1) ^ -(n & 1);
}

public sealed class ProtobufException(string message) : Exception(message);
