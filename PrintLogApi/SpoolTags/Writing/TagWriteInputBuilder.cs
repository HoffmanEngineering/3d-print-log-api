using PrintLogApi.Models;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>Either the input to write, or the refusal code that stops the write.</summary>
public sealed record TagWriteInputResult(TagWriteInput? Input, string? Refusal);

/// <summary>
/// Builds the <see cref="TagWriteInput"/> for a spool: each value from the spool, else from its
/// catalog entry, else from a fallback, which is then named in <see cref="TagWriteInput.Defaulted"/>.
/// </summary>
public static class TagWriteInputBuilder
{
    private const string GenericBrand = "Generic";
    private const double DefaultDiameterMm = 1.75;
    private const int DefaultWeightG = 1000;
    private const double DefaultDensity = 1.24;

    public static TagWriteInputResult Build(Filament spool, FilamentCatalogEntry? catalog)
    {
        var color = Hex(spool.ColorHex)
            ?? spool.Colors?.Select(Hex).FirstOrDefault(c => c is not null)
            ?? Hex(catalog?.ColorHex);
        if (color is null)
        {
            return new TagWriteInputResult(null, TagWriteRefusal.MissingColor);
        }

        var input = new TagWriteInput { ColorHex = color };

        var brand = Text(spool.Brand) ?? Text(catalog?.Manufacturer);
        if (brand is null)
        {
            input.Defaulted.Add("brand");
        }

        input.Brand = brand ?? GenericBrand;
        input.MaterialType = Text(spool.MaterialType) ?? Text(spool.MaterialCategoryNickname) ?? Text(catalog?.Material) ?? "PLA";
        input.DiameterMm = spool.DiameterMm is > 0 ? spool.DiameterMm.Value : DefaultDiameterMm;

        var defaults = MaterialTempDefaults.For(input.MaterialType);

        var hotend = Range(spool.TempRangeStart, spool.TempRangeEnd)
            ?? Range(spool.RecommendedTemp, null)
            ?? Range(catalog?.ExtruderTempMin, catalog?.ExtruderTempMax)
            ?? Range(catalog?.ExtruderTemp, null);
        if (hotend is null)
        {
            input.Defaulted.AddRange(["hotendMinC", "hotendMaxC"]);
        }

        (input.HotendMinC, input.HotendMaxC) = hotend ?? (defaults.HotendMin, defaults.HotendMax);

        var bed = Range(spool.RecommendedBedTemp, null)
            ?? Range(catalog?.BedTempMin, catalog?.BedTempMax)
            ?? Range(catalog?.BedTemp, null);
        if (bed is null)
        {
            input.Defaulted.AddRange(["bedMinC", "bedMaxC"]);
        }

        (input.BedMinC, input.BedMaxC) = bed ?? (defaults.BedMin, defaults.BedMax);

        int? weight = spool.InitialNominalWeightMg is > 0 ? (int)Math.Round(spool.InitialNominalWeightMg.Value / 1000.0) : null;
        weight ??= catalog?.WeightG is > 0 ? catalog.WeightG : null;
        if (weight is null)
        {
            input.Defaulted.Add("netWeightG");
        }

        input.NetWeightG = weight ?? DefaultWeightG;

        if (spool.InitialNominalLengthM is > 0)
        {
            input.LengthM = (int)Math.Round(spool.InitialNominalLengthM.Value);
        }
        else
        {
            var density = spool.MaterialDensityGramPerCubicCm > 0 ? spool.MaterialDensityGramPerCubicCm
                : catalog?.Density is > 0 ? catalog.Density
                : DefaultDensity;
            var radiusCm = input.DiameterMm / 20.0;
            var lengthCm = input.NetWeightG / density / (Math.PI * radiusCm * radiusCm);
            input.LengthM = (int)Math.Round(lengthCm / 100.0);
        }

        return new TagWriteInputResult(input, null);
    }

    private static (int, int)? Range(double? min, double? max)
    {
        var lo = min is > 0 ? min : max is > 0 ? max : null;
        var hi = max is > 0 ? max : lo;
        if (lo is null || hi is null)
        {
            return null;
        }

        var a = (int)Math.Round(lo.Value);
        var b = (int)Math.Round(hi.Value);
        return a <= b ? (a, b) : (b, a);
    }

    private static string? Text(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? Hex(string? value)
    {
        var hex = value?.Trim().TrimStart('#').ToUpperInvariant();
        return hex is { Length: 6 } && hex.All(Uri.IsHexDigit) ? hex : null;
    }
}

/// <summary>
/// Print temperatures for a material family, used only when neither the spool nor its catalog
/// entry has them. Our own values: middle-of-the-road ranges, not any vendor's table.
/// </summary>
public static class MaterialTempDefaults
{
    public sealed record Temps(int HotendMin, int HotendMax, int BedMin, int BedMax);

    private static readonly Temps Pla = new(190, 230, 50, 60);

    private static readonly Dictionary<string, Temps> ByFamily = new()
    {
        ["PLA"] = Pla,
        ["PLA+"] = new(200, 230, 50, 60),
        ["PETG"] = new(220, 250, 70, 85),
        ["ABS"] = new(230, 260, 90, 110),
        ["ASA"] = new(235, 265, 90, 110),
        ["TPU"] = new(210, 235, 30, 60),
        ["PA"] = new(250, 280, 70, 90),
        ["PC"] = new(260, 300, 100, 115),
        ["PVA"] = new(190, 215, 45, 60),
        ["HIPS"] = new(220, 250, 90, 110),
        ["PP"] = new(220, 250, 80, 100),
    };

    public static Temps For(string? material)
    {
        return MaterialFamily.Of(material) is { } family && ByFamily.TryGetValue(family, out var temps) ? temps : Pla;
    }
}

/// <summary>The base family of a free-text material type ("Silk PLA" → PLA, "PCTG" → PETG), or null.</summary>
public static class MaterialFamily
{
    private static readonly char[] Separators = [' ', '-', '_', '/', '(', ')', ','];

    // Checked in this order, so PETG wins over PET and PLA+ over PLA.
    private static readonly (string Token, string Family)[] Tokens =
    [
        ("PETG", "PETG"), ("PCTG", "PETG"), ("PET", "PETG"),
        ("PLA+", "PLA+"), ("PLA", "PLA"),
        ("ABS", "ABS"), ("ASA", "ASA"),
        ("TPU", "TPU"), ("TPE", "TPU"),
        ("PA", "PA"), ("PA6", "PA"), ("PA12", "PA"), ("NYLON", "PA"),
        ("PC", "PC"), ("PVA", "PVA"), ("HIPS", "HIPS"), ("PP", "PP"),
    ];

    public static string? Of(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
        {
            return null;
        }

        var upper = material.Trim().ToUpperInvariant();
        if (upper.Contains("PLA PLUS", StringComparison.Ordinal))
        {
            return "PLA+";
        }

        var tokens = upper.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var (token, family) in Tokens)
        {
            if (tokens.Contains(token))
            {
                return family;
            }
        }

        return null;
    }
}
