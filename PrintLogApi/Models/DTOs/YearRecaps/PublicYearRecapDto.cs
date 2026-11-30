using PrintLogApi.YearRecaps;

namespace PrintLogApi.Models.DTOs.YearRecaps;

/// <summary>
/// A recap its owner made public (spec §10). Only what the public page shows: never cost, notes,
/// printer names, email, or the title or photo of a print that is not Public.
/// <see cref="FeaturedPrint"/> is null unless the print of the year is itself Public.
/// </summary>
public sealed record PublicYearRecapDto(
    int Year,
    string DisplayName,
    string Persona,
    string? TopMaterial,
    int PrintCount,
    double PrintHours,
    double FilamentGrams,
    double FilamentMeters,
    double? SuccessRate,
    int? BusiestMonth,
    IReadOnlyList<PaletteEntry> Palette,
    IReadOnlyList<RecapBadgeRef> Badges,
    IReadOnlyList<int> PrintsByMonth,
    RecapFeaturedPrint? FeaturedPrint,
    int Version);
