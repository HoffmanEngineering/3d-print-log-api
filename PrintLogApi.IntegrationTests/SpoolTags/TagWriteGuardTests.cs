using PrintLogApi.SpoolTags;
using PrintLogApi.SpoolTags.Decoding;
using PrintLogApi.SpoolTags.Writing;
using Xunit;

namespace PrintLogApi.IntegrationTests.SpoolTags;

public class TagWriteGuardTests
{
    private readonly TagWriteGuard _guard = new(new TagDecoderRegistry(
    [
        new SnapmakerDecoder(), new AnycubicAceDecoder(), new NdefOpenSpoolDecoder(), new BambuDecoder(),
    ]));

    private static TagMemory Type2(byte[] data) => new(TagMemoryKind.Type2, data, null, []);

    private static byte[] Blank213() => (byte[])TagFixtures.Memory("blank-ev1-0416C55A061F91").Data.Clone();

    [Fact]
    public void ABlankTag_MayBeWritten()
    {
        Assert.Null(_guard.Check("04", TagFixtures.Memory("blank-ev1-0416C55A061F91"), false));
    }

    [Fact]
    public void AnAllZeroDataArea_MayBeWritten()
    {
        var data = Blank213();
        // User memory only (pages 4-39): the config pages after it keep AUTH0 = 0xFF.
        Array.Clear(data, 16, 40 * 4 - 16);
        Assert.Null(_guard.Check("04", Type2(data), false));
    }

    [Fact]
    public void AFactoryAnycubicTag_IsRefused()
    {
        Assert.Equal(TagWriteRefusal.ManufacturerTag, _guard.Check("53", TagFixtures.Memory("anycubic-539D1881020001"), false));
    }

    [Fact]
    public void AnAnycubicTagWrittenByAnotherTool_MayBeRewritten()
    {
        // ACE-RFID writes a real Anycubic SKU but no speeds.
        Assert.Null(_guard.Check("04", TagFixtures.Memory("anycubic-dng-0416DE5A061F91"), false));
    }

    [Fact]
    public void AnAnycubicTagWrittenHere_MayBeRewritten()
    {
        var input = new TagWriteInput { Brand = "Generic", MaterialType = "PLA", ColorHex = "FFFFFF", DiameterMm = 1.75 };
        var data = Blank213();
        foreach (var page in new AnycubicAceEncoder().Encode(input, Type2(data)).Pages!)
        {
            page.Data.CopyTo(data, page.Page * 4);
        }

        Assert.Null(_guard.Check("04", Type2(data), false));
    }

    [Theory]
    [InlineData("bambu-AEF31F97")]
    [InlineData("snapmaker-805BEC3E")]
    public void SignedManufacturerTags_AreRefused(string fixture)
    {
        Assert.Equal(TagWriteRefusal.ManufacturerTag, _guard.Check("AE", TagFixtures.Memory(fixture), false));
    }

    [Fact]
    public void AClassicTagThatDecodesAsNothing_IsUnsupported()
    {
        var memory = new TagMemory(TagMemoryKind.Classic, new byte[TagMemory.ClassicBytes], null, []);
        Assert.Equal(TagWriteRefusal.UnsupportedChip, _guard.Check("AE", memory, false));
    }

    [Fact]
    public void NfcVAndMissingMemory_AreUnsupported()
    {
        Assert.Equal(TagWriteRefusal.UnsupportedChip, _guard.Check("E0", new TagMemory(TagMemoryKind.NfcV, new byte[64], null, []), false));
        Assert.Equal(TagWriteRefusal.UnsupportedChip, _guard.Check("04", null, false));
    }

    [Fact]
    public void AnIncompleteRead_AsksToHoldStill()
    {
        // The dump stops before the end of the 144-byte data area: nothing can be said about the rest.
        var memory = Type2(Blank213()[..64]);
        Assert.Equal(TagWriteRefusal.HoldStill, _guard.Check("04", memory, false));
    }

    [Fact]
    public void LockBits_AreRefused()
    {
        var data = Blank213();
        data[10] = 0xF0;
        Assert.Equal(TagWriteRefusal.Locked, _guard.Check("04", Type2(data), false));
    }

    [Fact]
    public void DynamicLockBits_AreRefused()
    {
        var data = Blank213();
        data[40 * 4] = 0x01; // NTAG213 dynamic lock page
        Assert.Equal(TagWriteRefusal.Locked, _guard.Check("04", Type2(data), false));
    }

    [Fact]
    public void APasswordOverUserMemory_IsRefused_ButOneAfterItIsNot()
    {
        var data = Blank213();
        data[41 * 4 + 3] = 0x10; // AUTH0: pages 16 and up need the password
        Assert.Equal(TagWriteRefusal.Locked, _guard.Check("04", Type2(data), false));

        data[41 * 4 + 3] = 0x29; // from CFG0 on: user memory stays writable
        Assert.Null(_guard.Check("04", Type2(data), false));
    }

    [Fact]
    public void TheFactoryAnycubicTag_IsPasswordProtected_AndStillReportedAsAMakersTag()
    {
        var memory = TagFixtures.Memory("anycubic-539D1881020001");
        Assert.True(Type2Layout.IsLocked(memory.Data));
        Assert.Equal(TagWriteRefusal.ManufacturerTag, _guard.Check("04", memory, true));
    }

    [Fact]
    public void UnknownData_IsRefused_UnlessTheUserSaysOverwrite()
    {
        var data = Blank213();
        // A URL record: valid NDEF, but no format we know.
        byte[] url = [0x03, 0x0A, 0xD1, 0x01, 0x06, 0x55, 0x04, 0x61, 0x2E, 0x63, 0x6F, 0x6D, 0xFE];
        url.CopyTo(data, 16);

        Assert.Equal(TagWriteRefusal.UnknownData, _guard.Check("04", Type2(data), false));
        Assert.Null(_guard.Check("04", Type2(data), true));
    }

    [Fact]
    public void OverwriteNeverAppliesToAManufacturerTag()
    {
        Assert.Equal(TagWriteRefusal.ManufacturerTag, _guard.Check("53", TagFixtures.Memory("anycubic-539D1881020001"), true));
    }
}
