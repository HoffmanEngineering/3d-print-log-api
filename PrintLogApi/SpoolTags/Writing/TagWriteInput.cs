namespace PrintLogApi.SpoolTags.Writing;

/// <summary>
/// What a spool tag is written from, in one shape for every format: the spool's values with
/// every gap already filled. <see cref="Defaulted"/> names the fields (camelCase, as in
/// <see cref="TagReading"/>) that were filled from a fallback rather than taken from the spool or
/// its catalog entry, so a format can leave them off and the app can mark them.
/// </summary>
public sealed class TagWriteInput
{
    public string Brand { get; set; } = "";
    public string MaterialType { get; set; } = "";

    /// <summary>Six uppercase hex digits, no leading hash.</summary>
    public string ColorHex { get; set; } = "";
    public double DiameterMm { get; set; }
    public int NetWeightG { get; set; }
    public int LengthM { get; set; }
    public int HotendMinC { get; set; }
    public int HotendMaxC { get; set; }
    public int BedMinC { get; set; }
    public int BedMaxC { get; set; }
    public List<string> Defaulted { get; } = [];
}

/// <summary>Why a tag write was refused. The codes travel to the app as-is.</summary>
public static class TagWriteRefusal
{
    public const string UnsupportedChip = "unsupported-chip";
    public const string HoldStill = "hold-still";
    public const string Locked = "locked";
    public const string ManufacturerTag = "manufacturer-tag";
    public const string UnknownData = "unknown-data";
    public const string TooSmall = "too-small";
    public const string Unformatted = "unformatted";
    public const string MissingColor = "missing-color";
    public const string UnknownFormat = "unknown-format";
    public const string VerifyFailed = "verify-failed";

    /// <summary>One sentence for the person holding the phone.</summary>
    public static string Message(string code)
    {
        return code switch
        {
            UnsupportedChip => "This kind of tag can't be written here. Use an NTAG213, NTAG215 or NTAG216 sticker or card.",
            HoldStill => "The tag moved away before it was read. Hold it still against the phone and try again.",
            Locked => "This tag is locked and can't be rewritten.",
            ManufacturerTag => "This is a filament maker's own tag. It stays as it is; write to a blank tag instead.",
            UnknownData => "This tag already holds data 3D Print Log doesn't recognize.",
            TooSmall => "This tag is too small for that format. Use an NTAG215 or NTAG216.",
            Unformatted => "This tag isn't formatted for NDEF. Use a new NTAG215 or NTAG216.",
            MissingColor => "Add a color to this spool first: every spool tag carries one.",
            UnknownFormat => "That tag format isn't supported.",
            VerifyFailed => "The tag didn't read back as written. Hold it still and write it again.",
            _ => "The tag could not be written.",
        };
    }
}
