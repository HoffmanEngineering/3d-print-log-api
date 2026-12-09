using PrintLogApi.SpoolTags.Decoding;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>
/// Decides from the memory read in the same tap whether a tag may be written. A filament maker's
/// tag is never written, whatever the user says; data we do not recognize is written only when
/// the user has confirmed it.
/// </summary>
public sealed class TagWriteGuard(TagDecoderRegistry registry)
{
    /// <summary>Formats whose tags are signed by their maker: rewriting one only breaks it.</summary>
    private static readonly HashSet<string> SignedFormats = ["bambu", "snapmaker"];

    /// <summary>Formats a user (or a tool like this one) writes. Such a tag may be rewritten.</summary>
    private static readonly HashSet<string> UserFormats = [AnycubicAceEncoder.FormatName, OpenSpoolEncoder.FormatName];

    /// <summary>Bytes past page 4 that must be in the dump when the tag has no capability container.</summary>
    private const int MinCheckedBytes = 112;

    /// <returns>Null when the tag may be written, otherwise a <see cref="TagWriteRefusal"/> code.</returns>
    public string? Check(string uid, TagMemory? memory, bool overwriteUnknown)
    {
        if (memory is null)
        {
            return TagWriteRefusal.UnsupportedChip;
        }

        var result = registry.Decode(uid, memory);
        if (result.Outcome == TagDecodeOutcome.Partial)
        {
            return TagWriteRefusal.HoldStill;
        }

        // Before the chip check: a Bambu tag is Classic, and "it's the maker's tag" is the useful answer.
        if (result is { Outcome: TagDecodeOutcome.Decoded, Reading: { } reading }
            && IsMakers(result.DetectedFormat ?? reading.Format, reading))
        {
            return TagWriteRefusal.ManufacturerTag;
        }

        if (memory.Kind != TagMemoryKind.Type2)
        {
            return TagWriteRefusal.UnsupportedChip;
        }

        var area = Type2Layout.DataAreaBytes(memory.Data) ?? MinCheckedBytes;
        if (memory.Data.Length < Type2Layout.DataStart + area)
        {
            return TagWriteRefusal.HoldStill;
        }

        if (Type2Layout.IsLocked(memory.Data))
        {
            return TagWriteRefusal.Locked;
        }

        if (Type2Layout.IsBlank(memory.Data, area) || result.Outcome == TagDecodeOutcome.Blank)
        {
            return null;
        }

        if (result.Outcome == TagDecodeOutcome.Decoded && result.DetectedFormat is { } format && UserFormats.Contains(format))
        {
            return null;
        }

        return overwriteUnknown ? null : TagWriteRefusal.UnknownData;
    }

    /// <summary>
    /// Signed formats always. An Anycubic tag only with a SKU and speeds: factory tags fill both,
    /// while ACE-RFID writes a SKU but no speeds and this app writes neither.
    /// </summary>
    private static bool IsMakers(string? format, TagReading reading)
    {
        if (format is null)
        {
            return false;
        }

        if (SignedFormats.Contains(format))
        {
            return true;
        }

        return format == AnycubicAceEncoder.FormatName
            && !string.IsNullOrEmpty(reading.Sku)
            && (reading.Extras.ContainsKey("speedMinMmS") || reading.Extras.ContainsKey("speedMaxMmS"));
    }
}
