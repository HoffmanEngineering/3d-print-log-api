using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>
/// Writes OpenSpool tags: one NDEF <c>application/json</c> record at page 4, the inverse of
/// <c>NdefOpenSpoolDecoder</c>. Temperatures go on the tag only when the spool or its catalog
/// entry gives them; a fallback value would be read as a fact by the printer.
/// </summary>
public sealed class OpenSpoolEncoder : ITagEncoder
{
    public const string FormatName = "openspool";

    private const int MaxBrand = 64;
    private const int MaxType = 32;
    private const byte TlvNdef = 0x03;
    private const byte TlvTerminator = 0xFE;
    private const byte FlagMessageBegin = 0x80;
    private const byte FlagMessageEnd = 0x40;
    private const byte FlagShortRecord = 0x10;
    private const byte TnfMediaType = 0x02;

    private static readonly byte[] JsonType = Encoding.ASCII.GetBytes("application/json");

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // The payload is read by tag readers, never put into HTML: keep '+' in "PLA+" one byte.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Format => FormatName;

    public string Label => "OpenSpool";

    public IReadOnlyList<string> Notes { get; } =
    [
        "For OpenSpool readers. Use an NTAG215 or NTAG216 tag: an NTAG213 is usually too small.",
    ];

    public TagReading Preview(TagWriteInput input)
    {
        var reading = new TagReading
        {
            Format = FormatName,
            Brand = Cut(input.Brand, MaxBrand),
            MaterialType = Cut(input.MaterialType, MaxType),
            HotendMinC = Known(input, "hotendMinC", input.HotendMinC),
            HotendMaxC = Known(input, "hotendMaxC", input.HotendMaxC),
            BedMinC = Known(input, "bedMinC", input.BedMinC),
            BedMaxC = Known(input, "bedMaxC", input.BedMaxC),
        };
        reading.Colors.Add(input.ColorHex);
        return reading;
    }

    public TagEncodeResult Encode(TagWriteInput input, TagMemory existing)
    {
        if (Type2Layout.DataAreaBytes(existing.Data) is not { } area)
        {
            return TagEncodeResult.Refused(TagWriteRefusal.Unformatted);
        }

        var message = Record(Json(Preview(input)));
        var header = message.Length < 0xFF ? 2 : 4;
        var bytes = new byte[header + message.Length + 1];
        bytes[0] = TlvNdef;
        if (header == 2)
        {
            bytes[1] = (byte)message.Length;
        }
        else
        {
            bytes[1] = 0xFF;
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2, 2), (ushort)message.Length);
        }

        message.CopyTo(bytes, header);
        bytes[^1] = TlvTerminator;

        return bytes.Length > area
            ? TagEncodeResult.Refused(TagWriteRefusal.TooSmall)
            : new TagEncodeResult(Type2Layout.ToPages(bytes, Type2Layout.FirstDataPage), null);
    }

    private static byte[] Json(TagReading reading)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("protocol", "openspool");
            writer.WriteString("version", "1.0");
            writer.WriteString("type", reading.MaterialType);
            writer.WriteString("color_hex", reading.Colors[0]);
            writer.WriteString("brand", reading.Brand);
            WriteIfKnown(writer, "min_temp", reading.HotendMinC);
            WriteIfKnown(writer, "max_temp", reading.HotendMaxC);
            WriteIfKnown(writer, "bed_min_temp", reading.BedMinC);
            WriteIfKnown(writer, "bed_max_temp", reading.BedMaxC);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>One NDEF record, MB and ME set, short form when the payload allows.</summary>
    private static byte[] Record(byte[] payload)
    {
        var shortRecord = payload.Length <= 0xFF;
        var header = shortRecord ? 3 : 6;
        var record = new byte[header + JsonType.Length + payload.Length];
        record[0] = (byte)(FlagMessageBegin | FlagMessageEnd | TnfMediaType | (shortRecord ? FlagShortRecord : 0));
        record[1] = (byte)JsonType.Length;
        if (shortRecord)
        {
            record[2] = (byte)payload.Length;
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(2, 4), (uint)payload.Length);
        }

        JsonType.CopyTo(record, header);
        payload.CopyTo(record, header + JsonType.Length);
        return record;
    }

    private static void WriteIfKnown(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } v)
        {
            writer.WriteNumber(name, v);
        }
    }

    private static int? Known(TagWriteInput input, string field, int value)
    {
        return input.Defaulted.Contains(field) ? null : value;
    }

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}
