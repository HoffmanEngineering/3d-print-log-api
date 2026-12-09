namespace PrintLogApi.SpoolTags.Writing;

/// <summary>One 4-byte NFC Forum Type 2 page to write.</summary>
public sealed record TagPage(int Page, byte[] Data);

/// <summary>
/// Facts about an NFC Forum Type 2 tag (NTAG21x) read from its memory dump. Page 3 is the
/// capability container; user data starts at page 4 (byte 16).
/// </summary>
public static class Type2Layout
{
    public const int PageBytes = 4;
    public const int FirstDataPage = 4;
    public const int DataStart = FirstDataPage * PageBytes;

    private const int CapabilityOffset = 12;
    private const byte CapabilityMagic = 0xE1;
    private const int StaticLockOffset = 10;

    /// <summary>
    /// The data area size the capability container names (byte 2 × 8), or null when page 3 is not
    /// an NDEF capability container. The dump length is no guide: a read past the end wraps to
    /// page 0, so an NTAG213 dumps 192 bytes for a 144-byte data area.
    /// </summary>
    public static int? DataAreaBytes(byte[] data)
    {
        if (data.Length < CapabilityOffset + 4 || data[CapabilityOffset] != CapabilityMagic || data[CapabilityOffset + 2] == 0)
        {
            return null;
        }

        return data[CapabilityOffset + 2] * 8;
    }

    /// <summary>Any static lock bit set (page 2, bytes 2-3): at least one data page is read-only.</summary>
    public static bool IsLocked(byte[] data)
    {
        return data.Length > StaticLockOffset + 1 && (data[StaticLockOffset] != 0 || data[StaticLockOffset + 1] != 0);
    }

    /// <summary>Every byte of the first <paramref name="dataBytes"/> of the data area is zero.</summary>
    public static bool IsBlank(byte[] data, int dataBytes)
    {
        var end = Math.Min(data.Length, DataStart + dataBytes);
        return end > DataStart && data.AsSpan(DataStart, end - DataStart).IndexOfAnyExcept((byte)0) < 0;
    }

    /// <summary>Splits <paramref name="bytes"/> into pages from <paramref name="firstPage"/>, zero-padding the last.</summary>
    public static List<TagPage> ToPages(ReadOnlySpan<byte> bytes, int firstPage)
    {
        var pages = new List<TagPage>();
        for (var offset = 0; offset < bytes.Length; offset += PageBytes)
        {
            var page = new byte[PageBytes];
            bytes.Slice(offset, Math.Min(PageBytes, bytes.Length - offset)).CopyTo(page);
            pages.Add(new TagPage(firstPage + offset / PageBytes, page));
        }

        return pages;
    }
}

/// <summary>The pages to write, or the refusal code that stops the write.</summary>
public sealed record TagEncodeResult(IReadOnlyList<TagPage>? Pages, string? Refusal)
{
    public static TagEncodeResult Refused(string code) => new(null, code);
}

/// <summary>Turns a <see cref="TagWriteInput"/> into Type 2 pages for one tag format; the inverse of its decoder.</summary>
public interface ITagEncoder
{
    /// <summary>The format id, the same as its decoder's.</summary>
    string Format { get; }

    string Label { get; }

    /// <summary>Short caveats for the person writing the tag.</summary>
    IReadOnlyList<string> Notes { get; }

    /// <summary>What a reader would decode from the tag this input writes.</summary>
    TagReading Preview(TagWriteInput input);

    /// <summary>The pages for the tag whose current memory is <paramref name="existing"/> (Type 2, already vetted by the guard).</summary>
    TagEncodeResult Encode(TagWriteInput input, TagMemory existing);
}
