using PrintLogApi.SpoolTags;

namespace PrintLogApi.Models.DTOs.SpoolTags;

/// <summary>The tag formats a spool can be written in, the one to preselect first.</summary>
public class TagWriteOptionsDto
{
    public string? RecommendedFormat { get; set; }
    public List<TagWriteFormatDto>? Formats { get; set; }
}

/// <summary>One writable format: what it would put on the tag, or why it can't.</summary>
public class TagWriteFormatDto
{
    public string? Format { get; set; }
    public string? Label { get; set; }

    /// <summary>What a reader would decode from the written tag. Null when <see cref="Refusal"/> is set.</summary>
    public TagReading? Reading { get; set; }

    /// <summary>Reading fields filled from a fallback (camelCase names), for the app to mark.</summary>
    public List<string>? Defaulted { get; set; }
    public List<string>? Notes { get; set; }

    /// <summary>A refusal code when this spool can't be written in this format at all (no color).</summary>
    public string? Refusal { get; set; }
    public string? RefusalMessage { get; set; }
}

/// <summary>The tag under the phone and the format to write it in.</summary>
public class TagWriteRequest
{
    public string? Format { get; set; }
    public string? Uid { get; set; }
    public List<string>? Techs { get; set; }
    public TagMemoryDto? Memory { get; set; }

    /// <summary>The user confirmed overwriting data 3D Print Log does not recognize.</summary>
    public bool OverwriteUnknown { get; set; }
}

/// <summary>The pages to write, in order. Data is 8 uppercase hex digits per page.</summary>
public class TagWritePlanDto
{
    public string? Format { get; set; }
    public string? Uid { get; set; }
    public List<TagPageDto>? Pages { get; set; }
}

public class TagPageDto
{
    public int Page { get; set; }
    public string? Data { get; set; }
}

/// <summary>The tag as read back after writing it.</summary>
public class TagWriteConfirmRequest
{
    public string? Format { get; set; }
    public string? Uid { get; set; }
    public TagMemoryDto? Memory { get; set; }
}
