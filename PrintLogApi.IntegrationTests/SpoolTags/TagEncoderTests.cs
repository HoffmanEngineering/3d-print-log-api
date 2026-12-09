using System.Text;
using PrintLogApi.SpoolTags;
using PrintLogApi.SpoolTags.Decoding;
using PrintLogApi.SpoolTags.Writing;
using Xunit;

namespace PrintLogApi.IntegrationTests.SpoolTags;

public class TagEncoderTests
{
    private static TagWriteInput Input(Action<TagWriteInput>? change = null)
    {
        var input = new TagWriteInput
        {
            Brand = "Polymaker",
            MaterialType = "PLA",
            ColorHex = "FF7F32",
            DiameterMm = 1.75,
            NetWeightG = 1000,
            LengthM = 330,
            HotendMinC = 190,
            HotendMaxC = 230,
            BedMinC = 55,
            BedMaxC = 65,
        };
        change?.Invoke(input);
        return input;
    }

    /// <summary>A blank NTAG213 (the blank-ev1 fixture): CC E1 10 12 00, 144-byte data area.</summary>
    private static TagMemory Blank213() => TagFixtures.Memory("blank-ev1-0416C55A061F91");

    /// <summary>A blank NTAG215: the blank-ev1 header with CC E1 10 3E 00 (496-byte data area) and an empty NDEF message.</summary>
    private static TagMemory Blank215()
    {
        var data = new byte[540];
        Blank213().Data.AsSpan(0, 16).CopyTo(data);
        data[14] = 0x3E;
        data[16] = 0x03;
        data[18] = 0xFE;
        data[131 * 4 + 3] = 0xFF; // AUTH0: no password
        return new TagMemory(TagMemoryKind.Type2, data, null, []);
    }

    /// <summary>The blank tag's memory with the pages written over it.</summary>
    private static TagMemory Apply(TagMemory memory, IReadOnlyList<TagPage> pages)
    {
        var data = (byte[])memory.Data.Clone();
        foreach (var page in pages)
        {
            page.Data.CopyTo(data, page.Page * 4);
        }

        return new TagMemory(TagMemoryKind.Type2, data, null, []);
    }

    // ---- Type 2 layout ----

    [Fact]
    public void Type2_DataAreaComesFromTheCapabilityContainer()
    {
        Assert.Equal(144, Type2Layout.DataAreaBytes(Blank213().Data));
        var noCc = new byte[64];
        Assert.Null(Type2Layout.DataAreaBytes(noCc));
    }

    [Fact]
    public void Type2_LockBits()
    {
        var data = (byte[])Blank213().Data.Clone();
        Assert.False(Type2Layout.IsLocked(data));
        data[11] = 0x01;
        Assert.True(Type2Layout.IsLocked(data));
    }

    [Fact]
    public void Type2_IsBlank_OnlyWhenTheWholeDataAreaIsZero()
    {
        var data = new byte[192];
        Assert.True(Type2Layout.IsBlank(data, 144));
        data[16 + 143] = 1;
        Assert.False(Type2Layout.IsBlank(data, 144));
        Assert.False(Type2Layout.IsBlank(Blank213().Data, 144));
    }

    // ---- Anycubic ACE ----

    [Fact]
    public void Anycubic_WritesPages4To31_WithTheDecoderLayout()
    {
        var result = new AnycubicAceEncoder().Encode(Input(), Blank213());

        var pages = Assert.IsAssignableFrom<IReadOnlyList<TagPage>>(result.Pages);
        Assert.Equal(Enumerable.Range(4, 28), pages.Select(p => p.Page));
        var bytes = pages.SelectMany(p => p.Data).ToArray();

        Assert.Equal(new byte[] { 0x7B, 0x00, 0x65, 0x00 }, bytes[0..4]);
        Assert.All(bytes[4..24], b => Assert.Equal(0, b)); // no SKU
        Assert.Equal("Polymaker", Encoding.ASCII.GetString(bytes[24..33]));
        Assert.Equal("PLA", Encoding.ASCII.GetString(bytes[44..47]));
        Assert.Equal(new byte[] { 0xFF, 0x32, 0x7F, 0xFF }, bytes[64..68]); // A, B, G, R
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bytes[76..80]); // speeds stay zero
        Assert.Equal(new byte[] { 0xBE, 0x00, 0xE6, 0x00 }, bytes[80..84]); // 190, 230
        Assert.Equal(new byte[] { 0x37, 0x00, 0x41, 0x00 }, bytes[100..104]); // 55, 65
        Assert.Equal(new byte[] { 0xAF, 0x00, 0x4A, 0x01, 0xE8, 0x03, 0x00, 0x00 }, bytes[104..112]);
    }

    [Fact]
    public void Anycubic_RoundTripsThroughTheDecoder()
    {
        var encoder = new AnycubicAceEncoder();
        var memory = Apply(Blank213(), encoder.Encode(Input(), Blank213()).Pages!);
        var decoder = new AnycubicAceDecoder();

        Assert.True(decoder.CanDecode(memory));
        var reading = decoder.Decode("04", memory);

        Assert.Equal("Polymaker", reading.Brand);
        Assert.Equal("PLA", reading.MaterialType);
        Assert.Equal(["FF7F32"], reading.Colors);
        Assert.Equal((190, 230, 55, 65), (reading.HotendMinC, reading.HotendMaxC, reading.BedMinC, reading.BedMaxC));
        Assert.Equal(1.75, reading.DiameterMm);
        Assert.Equal((330, 1000), (reading.LengthM, reading.NetWeightG));
        Assert.Null(reading.Sku);
    }

    [Fact]
    public void Anycubic_PureBlackIsWrittenAs010101()
    {
        var pages = new AnycubicAceEncoder().Encode(Input(i => i.ColorHex = "000000"), Blank213()).Pages!;
        var bytes = pages.SelectMany(p => p.Data).ToArray();
        Assert.Equal(new byte[] { 0xFF, 0x01, 0x01, 0x01 }, bytes[64..68]);
    }

    [Fact]
    public void Anycubic_TextIsAsciiAndCutTo16Bytes()
    {
        var pages = new AnycubicAceEncoder().Encode(
            Input(i => i.Brand = "Prüsament Galaxy Edition Extra"), Blank213()).Pages!;
        var bytes = pages.SelectMany(p => p.Data).ToArray();

        Assert.Equal("Prsament Galaxy ", Encoding.ASCII.GetString(bytes[24..40]));
        Assert.All(bytes[40..44], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData("pla", "PLA")]
    [InlineData("PLA+", "PLA+")]
    [InlineData("PLA Silk", "PLA")]
    [InlineData("Silk PLA", "PLA")]
    [InlineData("PETG HF", "PETG")]
    [InlineData("PCTG", "PETG")]
    [InlineData("PETG-CF", "PETG-CF")]
    [InlineData("tpu 95a", "TPU")]
    [InlineData("Nylon", "PA")]
    [InlineData("WOOD", "WOOD")]
    public void Anycubic_MaterialIsMappedOntoTheAceList(string material, string expected)
    {
        Assert.Equal(expected, AnycubicAceEncoder.AceMaterial(material));
    }

    [Fact]
    public void Anycubic_RefusesAChipWhoseDataAreaIsTooSmall()
    {
        var data = (byte[])Blank213().Data.Clone();
        data[14] = 0x06; // 48 bytes, an Ultralight
        var result = new AnycubicAceEncoder().Encode(Input(), new TagMemory(TagMemoryKind.Type2, data, null, []));
        Assert.Equal(TagWriteRefusal.TooSmall, result.Refusal);
    }

    [Fact]
    public void Anycubic_PreviewIsWhatTheDecoderWouldRead()
    {
        var preview = new AnycubicAceEncoder().Preview(Input(i => i.MaterialType = "PLA Silk"));
        Assert.Equal("anycubic-ace", preview.Format);
        Assert.Equal("PLA", preview.MaterialType);
        Assert.Equal(190, preview.HotendMinC);
    }

    // ---- OpenSpool ----

    [Fact]
    public void OpenSpool_WritesOneJsonNdefRecordAtPage4()
    {
        var input = Input(i => i.Defaulted.AddRange(["bedMinC", "bedMaxC"]));
        var pages = new OpenSpoolEncoder().Encode(input, Blank215()).Pages!;
        var bytes = pages.SelectMany(p => p.Data).ToArray();

        Assert.Equal(4, pages[0].Page);
        Assert.Equal(0x03, bytes[0]); // NDEF TLV
        var json = Encoding.UTF8.GetString(bytes, 2 + 3 + 16, bytes[4]);
        Assert.Equal(
            """{"protocol":"openspool","version":"1.0","type":"PLA","color_hex":"FF7F32","brand":"Polymaker","min_temp":190,"max_temp":230}""",
            json);
        Assert.Equal(0xFE, bytes[2 + bytes[1]]); // terminator after the message
    }

    [Fact]
    public void OpenSpool_RoundTripsThroughTheDecoder()
    {
        var memory = Apply(Blank215(), new OpenSpoolEncoder().Encode(Input(), Blank215()).Pages!);
        var reading = new NdefOpenSpoolDecoder().Decode("04", memory);

        Assert.Equal("Polymaker", reading.Brand);
        Assert.Equal("PLA", reading.MaterialType);
        Assert.Equal(["FF7F32"], reading.Colors);
        Assert.Equal((190, 230, 55, 65), (reading.HotendMinC, reading.HotendMaxC, reading.BedMinC, reading.BedMaxC));
    }

    [Fact]
    public void OpenSpool_OmitsDefaultedTemps()
    {
        var input = Input(i => i.Defaulted.AddRange(["hotendMinC", "hotendMaxC", "bedMinC", "bedMaxC"]));
        var memory = Apply(Blank215(), new OpenSpoolEncoder().Encode(input, Blank215()).Pages!);
        var reading = new NdefOpenSpoolDecoder().Decode("04", memory);

        Assert.Null(reading.HotendMinC);
        Assert.Null(reading.BedMaxC);
        Assert.Null(new OpenSpoolEncoder().Preview(input).HotendMinC);
    }

    [Fact]
    public void OpenSpool_RefusesAnUnformattedTag()
    {
        var data = (byte[])Blank215().Data.Clone();
        Array.Clear(data, 12, 4);
        var result = new OpenSpoolEncoder().Encode(Input(), new TagMemory(TagMemoryKind.Type2, data, null, []));
        Assert.Equal(TagWriteRefusal.Unformatted, result.Refusal);
    }

    [Fact]
    public void OpenSpool_RefusesAMessageThatDoesNotFit()
    {
        // A record with temps is about 147 bytes; an NTAG213 holds 144.
        var result = new OpenSpoolEncoder().Encode(Input(), Blank213());
        Assert.Equal(TagWriteRefusal.TooSmall, result.Refusal);
    }

    [Fact]
    public void OpenSpool_CutsTheBrandTo64Characters_SoTheRecordStaysShort()
    {
        var input = Input(i => i.Brand = new string('B', 300));
        var memory = Apply(Blank215(), new OpenSpoolEncoder().Encode(input, Blank215()).Pages!);
        var reading = new NdefOpenSpoolDecoder().Decode("04", memory);
        Assert.Equal(64, reading.Brand!.Length); // brand is cut to 64 characters
    }

    [Fact]
    public void OpenSpool_WritesOnlyThePagesTheMessageNeeds()
    {
        var pages = new OpenSpoolEncoder().Encode(Input(), Blank215()).Pages!;
        var bytes = pages.SelectMany(p => p.Data).ToArray();
        var used = 2 + bytes[1] + 1; // TLV header, message, terminator

        // Whatever follows the terminator is ignored by readers, so it is left as it was.
        Assert.Equal((used + 3) / 4, pages.Count);
        Assert.Equal(Enumerable.Range(4, pages.Count), pages.Select(p => p.Page));
    }
}
