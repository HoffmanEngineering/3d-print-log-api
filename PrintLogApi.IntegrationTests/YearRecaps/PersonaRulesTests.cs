using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class PersonaRulesTests
{
    /// <summary>A non-light year that matches no rule: 20 prints of 2 h, one printer, daytime, mixed materials.</summary>
    internal static YearRecapStats Plain(int prints = 20, double hours = 40) => new(
        SchemaVersion: 1,
        PrintCount: prints,
        SuccessCount: prints,
        PrintHours: hours,
        FilamentGrams: 1000,
        FilamentMeters: 330,
        FilamentMl: null,
        TotalCost: null,
        Currency: null,
        CostPerPrint: null,
        SuccessRate: 90,
        SuccessRateH1: 90,
        SuccessRateH2: 90,
        TopPrinter: new RecapPrinter("Printer", prints, hours),
        TopMaterial: new RecapMaterial("PLA", 500),
        LongestPrint: null,
        PrintsByMonth: new int[12],
        HoursByMonth: new double[12],
        BusiestMonth: 1,
        BusiestHour: 12,
        NightShare: 0.1,
        ActivePrinters: 1,
        DistinctColors: 3,
        Palette: [],
        Failures: new RecapFailures(0, 0, 0, 0, null),
        Badges: [],
        FilamentComparison: null,
        PrintsPercentile: null,
        HoursPercentile: null,
        IsLight: prints <= 4,
        IsQuiet: false,
        LastPrintAt: null);

    [Fact]
    public void Plain_IsMaker() => Assert.Equal(PersonaRules.Maker, PersonaRules.Choose(Plain()));

    [Theory]
    [InlineData(3, PersonaRules.PrintFarm)]
    [InlineData(2, PersonaRules.Maker)]
    public void PrintFarm_AtThreePrinters(int printers, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain() with { ActivePrinters = printers }));

    [Theory]
    [InlineData(0.5, 10, PersonaRules.NightShift)]
    [InlineData(0.49, 10, PersonaRules.Maker)]
    [InlineData(0.5, 9, PersonaRules.Maker)]
    public void NightShift_HalfAtNightAndTenPrints(double share, int prints, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain(prints, prints * 2) with { NightShare = share }));

    [Theory]
    [InlineData(5, 30.5, PersonaRules.Marathoner)]
    [InlineData(5, 30, PersonaRules.Maker)] // exactly 6 h average: not longer than 6
    [InlineData(4, 30, PersonaRules.Maker)] // light
    public void Marathoner_AverageOverSixHours(int prints, double hours, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain(prints, hours)));

    [Theory]
    [InlineData(100, 99, PersonaRules.PrototypeMachine)]
    [InlineData(100, 100, PersonaRules.Maker)] // exactly 1 h average: not under 1
    [InlineData(99, 50, PersonaRules.Maker)]
    public void PrototypeMachine_HundredPrintsUnderAnHour(int prints, double hours, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain(prints, hours)));

    [Theory]
    [InlineData(800, 10, PersonaRules.MaterialPurist)]
    [InlineData(799, 10, PersonaRules.Maker)]
    [InlineData(800, 9, PersonaRules.Maker)]
    public void MaterialPurist_EightyPercentOfGrams(double topGrams, int prints, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain(prints, prints * 2) with { TopMaterial = new RecapMaterial("PETG", topGrams) }));

    [Theory]
    [InlineData(8, PersonaRules.RainbowMaker)]
    [InlineData(7, PersonaRules.Maker)]
    public void RainbowMaker_EightColors(int colors, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain() with { DistinctColors = colors }));

    [Theory]
    [InlineData(70, 80, PersonaRules.ComebackKid)]
    [InlineData(70, 79.9, PersonaRules.Maker)]
    public void ComebackKid_TenPointsBetterInTheSecondHalf(double h1, double h2, string expected)
        => Assert.Equal(expected, PersonaRules.Choose(Plain() with { SuccessRateH1 = h1, SuccessRateH2 = h2 }));

    [Fact]
    public void ComebackKid_NeedsBothHalves()
        => Assert.Equal(PersonaRules.Maker, PersonaRules.Choose(Plain() with { SuccessRateH1 = null, SuccessRateH2 = 100 }));

    [Fact]
    public void Order_PrintFarmBeatsNightShift()
        => Assert.Equal(PersonaRules.PrintFarm, PersonaRules.Choose(Plain() with { ActivePrinters = 3, NightShare = 0.9 }));

    [Fact]
    public void Order_NightShiftBeatsRainbow()
        => Assert.Equal(PersonaRules.NightShift, PersonaRules.Choose(Plain() with { NightShare = 0.9, DistinctColors = 20 }));

    [Fact]
    public void LightUser_IsMaker()
        => Assert.Equal(PersonaRules.Maker, PersonaRules.Choose(Plain(4, 40) with { ActivePrinters = 5, DistinctColors = 20 }));

    [Fact]
    public void Titles()
    {
        Assert.Equal("PETG Purist", PersonaRules.Title(PersonaRules.MaterialPurist, "PETG"));
        Assert.Equal("The Maker", PersonaRules.Title(PersonaRules.Maker));
        Assert.Equal(8, PersonaRules.Keys.Count);
    }

    // Production's material type labels carry a description ("PLA (Polylactic Acid)"), which made
    // "PLA (Polylactic Acid) Purist" the most common purist title in the first 2026 run.
    [Theory]
    [InlineData("PLA (Polylactic Acid)", "PLA Purist")]
    [InlineData("  PETG (Polyethylene Terephthalate Glycol)  ", "PETG Purist")]
    [InlineData("PLA+", "PLA+ Purist")]
    [InlineData("(Unnamed)", "(Unnamed) Purist")]
    public void PuristTitle_DropsTheMaterialsDescription(string material, string expected)
        => Assert.Equal(expected, PersonaRules.Title(PersonaRules.MaterialPurist, material));
}
