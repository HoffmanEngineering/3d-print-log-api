using System.Buffers.Binary;
using System.Text;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>
/// Writes Anycubic ACE spool tags: pages 4-31 in the layout <c>AnycubicAceDecoder</c> reads. The
/// SKU and speed fields stay zero, so a tag written here never passes for a factory tag (see
/// <see cref="TagWriteGuard"/>).
/// </summary>
public sealed class AnycubicAceEncoder : ITagEncoder
{
    public const string FormatName = "anycubic-ace";

    private const int RecordBytes = 112; // bytes 16-127
    private const int TextBytes = 16;

    // Offsets into the record, which starts at tag byte 16.
    private const int BrandOffset = 40 - 16;
    private const int MaterialOffset = 60 - 16;
    private const int ColorOffset = 80 - 16;
    private const int HotendOffset = 96 - 16;
    private const int BedOffset = 116 - 16;
    private const int DiameterOffset = 120 - 16;

    private static readonly byte[] Magic = [0x7B, 0x00, 0x65, 0x00];

    // Material types the ACE knows. PCTG is left out on purpose: the ACE shows it as PC.
    private static readonly HashSet<string> AceMaterials =
    [
        "ABS", "ASA", "ASA-CF", "BVOH", "HIPS", "PA", "PA-CF", "PA-GF", "PBT", "PC", "PEBA", "PET",
        "PET-CF", "PETG", "PETG-CF", "PETG-GF", "PLA", "PLA+", "PLA-CF", "PP", "PP-CF", "PPS",
        "PPS-CF", "PVA", "TPU",
    ];

    public string Format => FormatName;

    public string Label => "Anycubic ACE";

    public IReadOnlyList<string> Notes { get; } =
    [
        "For the Anycubic ACE and ACE Pro. Use an NTAG213, NTAG215 or NTAG216 tag.",
        "Anycubic Slicer Next matches the tag to a filament preset only if you have one with the same brand and material.",
    ];

    /// <summary>The ACE material name for a free-text material type.</summary>
    public static string AceMaterial(string material)
    {
        var upper = material.Trim().ToUpperInvariant();
        if (AceMaterials.Contains(upper))
        {
            return upper;
        }

        return MaterialFamily.Of(upper) ?? Ascii(upper, TextBytes);
    }

    public TagReading Preview(TagWriteInput input)
    {
        var reading = new TagReading
        {
            Format = FormatName,
            Brand = Ascii(input.Brand, TextBytes),
            MaterialType = AceMaterial(input.MaterialType),
            Alpha = 0xFF,
            DiameterMm = Math.Round(input.DiameterMm * 100) / 100,
            NetWeightG = U16(input.NetWeightG),
            LengthM = U16(input.LengthM),
            HotendMinC = U16(input.HotendMinC),
            HotendMaxC = U16(input.HotendMaxC),
            BedMinC = U16(input.BedMinC),
            BedMaxC = U16(input.BedMaxC),
        };
        reading.Colors.Add(input.ColorHex);
        return reading;
    }

    public TagEncodeResult Encode(TagWriteInput input, TagMemory existing)
    {
        if (Type2Layout.DataAreaBytes(existing.Data) is { } area && area < RecordBytes)
        {
            return TagEncodeResult.Refused(TagWriteRefusal.TooSmall);
        }

        var record = new byte[RecordBytes];
        Magic.CopyTo(record, 0);
        Encoding.ASCII.GetBytes(Ascii(input.Brand, TextBytes)).CopyTo(record, BrandOffset);
        Encoding.ASCII.GetBytes(AceMaterial(input.MaterialType)).CopyTo(record, MaterialOffset);

        // The ACE shows pure black as transparent, so black goes on the tag as 010101.
        var color = input.ColorHex == "000000" ? "010101" : input.ColorHex;
        var rgb = Convert.FromHexString(color);
        record[ColorOffset] = 0xFF;
        record[ColorOffset + 1] = rgb[2];
        record[ColorOffset + 2] = rgb[1];
        record[ColorOffset + 3] = rgb[0];

        PutU16(record, HotendOffset, input.HotendMinC);
        PutU16(record, HotendOffset + 2, input.HotendMaxC);
        PutU16(record, BedOffset, input.BedMinC);
        PutU16(record, BedOffset + 2, input.BedMaxC);
        PutU16(record, DiameterOffset, (int)Math.Round(input.DiameterMm * 100));
        PutU16(record, DiameterOffset + 2, input.LengthM);
        PutU16(record, DiameterOffset + 4, input.NetWeightG);

        return new TagEncodeResult(Type2Layout.ToPages(record, Type2Layout.FirstDataPage), null);
    }

    /// <summary>Printable ASCII only (anything else is dropped), cut to <paramref name="max"/> bytes.</summary>
    private static string Ascii(string text, int max)
    {
        var ascii = new string(text.Where(c => c is >= ' ' and <= '~').ToArray());
        return ascii.Length > max ? ascii[..max] : ascii;
    }

    private static int U16(int value) => Math.Clamp(value, 0, ushort.MaxValue);

    private static void PutU16(byte[] buffer, int offset, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)U16(value));
    }
}
