using PrintLogApi.YearRecaps;

namespace PrintLogApi.Models.DTOs.YearRecaps;

/// <summary>
/// The signed-in user's year recap ("Sliced"). <see cref="IsFinal"/> false means "so far, updated
/// nightly". <see cref="Version"/> changes whenever the stats, persona or featured print do; it is
/// the share images' <c>?v=</c>.
/// </summary>
public sealed record YearRecapDto(
    int Year,
    YearRecapStats Stats,
    string Persona,
    YearRecapCommunityStats? Community,
    bool IsFinal,
    DateTimeOffset ComputedAt,
    bool IsPublic,
    string? PublicUrl,
    RecapFeaturedPrint? FeaturedPrint,
    int Version);

/// <summary>
/// The print of the year. <see cref="IsDefault"/> is true when the user has not picked one (the
/// longest successful print with a photo). <see cref="ThumbnailUrl"/> is relative to the API base
/// URL, as every thumbnail URL is.
/// </summary>
public sealed record RecapFeaturedPrint(long Id, string? Title, string? ThumbnailUrl, bool IsPublic, bool IsDefault);

public class SetFeaturedPrintRequest
{
    /// <summary>One of the user's prints from the year, or null to go back to the default.</summary>
    public long? PrintId { get; set; }
}

public class SetRecapVisibilityRequest
{
    public bool IsPublic { get; set; }
}

/// <summary>The public page's URL while the recap is public, else null.</summary>
public sealed record RecapVisibilityDto(string? PublicUrl);
