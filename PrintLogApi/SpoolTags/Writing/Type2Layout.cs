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

    /// <summary>
    /// At least one data page can't be written: a static lock bit (page 2, bytes 2-3), a dynamic
    /// lock bit, or a password (AUTH0) covering user memory. The last two are found only on an
    /// NTAG213/215/216, named by the capability container's size byte, and only when the dump
    /// reaches the configuration pages.
    /// </summary>
    public static bool IsLocked(byte[] data)
    {
        if (data.Length > StaticLockOffset + 1 && (data[StaticLockOffset] != 0 || data[StaticLockOffset + 1] != 0))
        {
            return true;
        }

        if (DynamicLockPage(data) is not { } lockPage)
        {
            return false;
        }

        // The dynamic lock page's first three bytes, then CFG0 on the next page: AUTH0 is its
        // fourth byte, the first page a password guards. Past the last user page means none.
        var lockOffset = lockPage * PageBytes;
        if (data.Length >= lockOffset + 3 && data.AsSpan(lockOffset, 3).IndexOfAnyExcept((byte)0) >= 0)
        {
            return true;
        }

        var auth0 = lockOffset + PageBytes + 3;
        return data.Length > auth0 && data[auth0] < lockPage;
    }

    /// <summary>The NTAG's dynamic lock page, which follows its last user page; null for other chips.</summary>
    private static int? DynamicLockPage(byte[] data)
    {
        if (data.Length < CapabilityOffset + 4 || data[CapabilityOffset] != CapabilityMagic)
        {
            return null;
        }

        return data[CapabilityOffset + 2] switch
        {
            0x12 => 40, // NTAG213
            0x3E => 130, // NTAG215
            0x6D => 226, // NTAG216
            _ => null,
        };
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
