using PrintLogApi.Models;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

/// <summary>Seeding for year recap tests, on top of <c>CampaignTestData</c>.</summary>
internal static class YearRecapTestData
{
    public static async Task<Filament> FilamentAsync(
        PrintLogContext db,
        long userId,
        string? hex,
        string materialType = "PLA",
        string? colorName = null,
        List<string>? colors = null)
    {
        var filament = new Filament
        {
            Id = Guid.NewGuid(),
            Brand = "Test",
            DisplayName = $"{materialType} {hex ?? "none"}",
            MaterialType = materialType,
            MaterialCategoryNickname = "filament",
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            ColorHex = hex,
            ColorName = colorName,
            Colors = colors,
            IsActive = true,
            CreatedById = userId,
            UpdatedById = userId,
        };
        db.Filaments.Add(filament);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return filament;
    }

    public static async Task UsageAsync(PrintLogContext db, long printId, Filament? filament, double grams)
    {
        db.PrintFilament.Add(new PrintFilament
        {
            Id = Guid.NewGuid(),
            PrintId = printId,
            FilamentId = filament?.Id,
            AmountMg = (int)Math.Round(grams * 1000),
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
