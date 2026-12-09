using PrintLogApi.Models;
using PrintLogApi.SpoolTags.Writing;
using Xunit;

namespace PrintLogApi.IntegrationTests.SpoolTags;

public class TagWriteInputBuilderTests
{
    private static Filament Spool(Action<Filament>? change = null)
    {
        var filament = new Filament
        {
            Brand = "Polymaker",
            MaterialType = "PLA",
            MaterialCategoryNickname = "PLA",
            MaterialDensityGramPerCubicCm = 1.24,
            ColorHex = "FF7F32",
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
        };
        change?.Invoke(filament);
        return filament;
    }

    [Fact]
    public void SpoolValues_AreUsed_AndNothingIsDefaulted_WhenTheSpoolHasTemps()
    {
        var result = TagWriteInputBuilder.Build(Spool(f =>
        {
            f.TempRangeStart = 200;
            f.TempRangeEnd = 220;
            f.RecommendedBedTemp = 60;
        }), null);

        var input = Assert.IsType<TagWriteInput>(result.Input);
        Assert.Equal("Polymaker", input.Brand);
        Assert.Equal("PLA", input.MaterialType);
        Assert.Equal("FF7F32", input.ColorHex);
        Assert.Equal((200, 220), (input.HotendMinC, input.HotendMaxC));
        Assert.Equal((60, 60), (input.BedMinC, input.BedMaxC));
        Assert.Equal(1000, input.NetWeightG);
        Assert.Empty(input.Defaulted);
    }

    [Fact]
    public void OneEndOfTheTempRange_FillsBoth()
    {
        var input = TagWriteInputBuilder.Build(Spool(f => f.TempRangeEnd = 215), null).Input!;
        Assert.Equal((215, 215), (input.HotendMinC, input.HotendMaxC));
    }

    [Fact]
    public void RecommendedTemp_FillsTheHotendWhenThereIsNoRange()
    {
        var input = TagWriteInputBuilder.Build(Spool(f => f.RecommendedTemp = 210), null).Input!;
        Assert.Equal((210, 210), (input.HotendMinC, input.HotendMaxC));
        Assert.DoesNotContain("hotendMinC", input.Defaulted);
    }

    [Fact]
    public void CatalogTemps_FillWhatTheSpoolLacks()
    {
        var catalog = new FilamentCatalogEntry
        {
            Id = "polymaker_pla_orange",
            Manufacturer = "Polymaker",
            Name = "PolyLite PLA",
            Material = "PLA",
            ExtruderTempMin = 195,
            ExtruderTempMax = 225,
            BedTemp = 55,
        };

        var input = TagWriteInputBuilder.Build(Spool(), catalog).Input!;

        Assert.Equal((195, 225), (input.HotendMinC, input.HotendMaxC));
        Assert.Equal((55, 55), (input.BedMinC, input.BedMaxC));
        Assert.Empty(input.Defaulted);
    }

    [Fact]
    public void MissingTemps_ComeFromTheMaterialTable_AndAreMarkedDefaulted()
    {
        var input = TagWriteInputBuilder.Build(Spool(f => f.MaterialType = "PETG HF"), null).Input!;

        Assert.Equal((220, 250), (input.HotendMinC, input.HotendMaxC));
        Assert.Equal((70, 85), (input.BedMinC, input.BedMaxC));
        Assert.Equal(["hotendMinC", "hotendMaxC", "bedMinC", "bedMaxC"], input.Defaulted);
    }

    [Fact]
    public void AnUnknownMaterial_UsesThePlaRow()
    {
        var input = TagWriteInputBuilder.Build(Spool(f => f.MaterialType = "Wood"), null).Input!;
        Assert.Equal((190, 230, 50, 60), (input.HotendMinC, input.HotendMaxC, input.BedMinC, input.BedMaxC));
    }

    [Fact]
    public void NoColorAnywhere_IsMissingColor()
    {
        var result = TagWriteInputBuilder.Build(Spool(f => f.ColorHex = null), null);
        Assert.Null(result.Input);
        Assert.Equal(TagWriteRefusal.MissingColor, result.Refusal);
    }

    [Fact]
    public void ColorFallsBackToTheColorsListThenTheCatalog()
    {
        var fromList = TagWriteInputBuilder.Build(Spool(f =>
        {
            f.ColorHex = null;
            f.Colors = ["#00ff00", "0000FF"];
        }), null).Input!;
        Assert.Equal("00FF00", fromList.ColorHex);

        var catalog = new FilamentCatalogEntry { Id = "x", Manufacturer = "M", Name = "N", Material = "PLA", ColorHex = "123abc" };
        var fromCatalog = TagWriteInputBuilder.Build(Spool(f => f.ColorHex = null), catalog).Input!;
        Assert.Equal("123ABC", fromCatalog.ColorHex);
    }

    [Fact]
    public void BrandFallsBackToTheCatalogThenGeneric()
    {
        var catalog = new FilamentCatalogEntry { Id = "x", Manufacturer = "eSun", Name = "N", Material = "PLA" };
        Assert.Equal("eSun", TagWriteInputBuilder.Build(Spool(f => f.Brand = " "), catalog).Input!.Brand);

        var generic = TagWriteInputBuilder.Build(Spool(f => f.Brand = null), null).Input!;
        Assert.Equal("Generic", generic.Brand);
        Assert.Contains("brand", generic.Defaulted);
    }

    [Fact]
    public void MaterialFallsBackToTheCategoryNickname()
    {
        var input = TagWriteInputBuilder.Build(Spool(f =>
        {
            f.MaterialType = null;
            f.MaterialCategoryNickname = "ABS";
        }), null).Input!;
        Assert.Equal("ABS", input.MaterialType);
    }

    [Fact]
    public void Length_IsComputedFromWeightDensityAndDiameter()
    {
        // 1000 g of PLA at 1.24 g/cm³ and 1.75 mm: about 335 m.
        var input = TagWriteInputBuilder.Build(Spool(), null).Input!;
        Assert.InRange(input.LengthM, 334, 336);
    }

    [Fact]
    public void Length_UsesTheSpoolsNominalLengthWhenSet()
    {
        var input = TagWriteInputBuilder.Build(Spool(f => f.InitialNominalLengthM = 330), null).Input!;
        Assert.Equal(330, input.LengthM);
    }

    [Fact]
    public void WeightFallsBackToTheCatalogThen1000g()
    {
        var catalog = new FilamentCatalogEntry { Id = "x", Manufacturer = "M", Name = "N", Material = "PLA", WeightG = 750 };
        Assert.Equal(750, TagWriteInputBuilder.Build(Spool(f => f.InitialNominalWeightMg = null), catalog).Input!.NetWeightG);

        var fallback = TagWriteInputBuilder.Build(Spool(f => f.InitialNominalWeightMg = null), null).Input!;
        Assert.Equal(1000, fallback.NetWeightG);
        Assert.Contains("netWeightG", fallback.Defaulted);
    }

    [Fact]
    public void DiameterDefaultsTo175()
    {
        Assert.Equal(1.75, TagWriteInputBuilder.Build(Spool(f => f.DiameterMm = null), null).Input!.DiameterMm);
    }
}
