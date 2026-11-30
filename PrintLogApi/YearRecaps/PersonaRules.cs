namespace PrintLogApi.YearRecaps;

/// <summary>
/// The year's persona (spec §6): the first rule that matches wins, in the order below. Light users
/// are always <see cref="Maker"/>. Every threshold lives here, and each has a boundary test; after
/// the first production run, a persona other than <see cref="Maker"/> that takes more than 40% of
/// non-light users gets its threshold raised here.
/// </summary>
public static class PersonaRules
{
    public const string PrintFarm = "print-farm";
    public const string NightShift = "night-shift";
    public const string Marathoner = "marathoner";
    public const string PrototypeMachine = "prototype-machine";
    public const string MaterialPurist = "material-purist";
    public const string RainbowMaker = "rainbow-maker";
    public const string ComebackKid = "comeback-kid";
    public const string Maker = "maker";

    public const int PrintFarmMinPrinters = 3;
    public const double NightShiftMinShare = 0.5;
    public const int NightShiftMinPrints = 10;
    public const double MarathonerMinAverageHours = 6;
    public const int MarathonerMinPrints = 5;
    public const int PrototypeMinPrints = 100;
    public const double PrototypeMaxAverageHours = 1;
    public const double PuristMinShare = 0.8;
    public const int PuristMinPrints = 10;
    public const int RainbowMinColors = 8;
    public const double ComebackMinGain = 10;

    /// <summary>Every key, in rule order. The UI has art and copy for each.</summary>
    public static readonly IReadOnlyList<string> Keys =
        [PrintFarm, NightShift, Marathoner, PrototypeMachine, MaterialPurist, RainbowMaker, ComebackKid, Maker];

    /// <summary>Display titles. <see cref="MaterialPurist"/> is "{Material} Purist", built from <c>TopMaterial.Label</c>.</summary>
    public static string Title(string key, string? material = null) => key switch
    {
        PrintFarm => "Print Farm Operator",
        NightShift => "The Night Shift",
        Marathoner => "Marathoner",
        PrototypeMachine => "Prototype Machine",
        MaterialPurist => string.IsNullOrWhiteSpace(material) ? "Material Purist" : $"{ShortMaterial(material)} Purist",
        RainbowMaker => "Rainbow Maker",
        ComebackKid => "Comeback Kid",
        _ => "The Maker",
    };

    /// <summary>
    /// A material type label without its trailing description: "PLA (Polylactic Acid)" becomes
    /// "PLA". A label that is nothing but a parenthetical is kept whole.
    /// </summary>
    private static string ShortMaterial(string material)
    {
        var label = material.Trim();
        var open = label.IndexOf(" (", StringComparison.Ordinal);
        return open > 0 && label.EndsWith(')') ? label[..open].TrimEnd() : label;
    }

    public static string Choose(YearRecapStats s)
    {
        if (s.IsLight || s.PrintCount <= 0)
        {
            return Maker;
        }

        var averageHours = s.PrintHours / s.PrintCount;

        if (s.ActivePrinters >= PrintFarmMinPrinters) return PrintFarm;
        if (s.NightShare >= NightShiftMinShare && s.PrintCount >= NightShiftMinPrints) return NightShift;
        if (averageHours > MarathonerMinAverageHours && s.PrintCount >= MarathonerMinPrints) return Marathoner;
        if (s.PrintCount >= PrototypeMinPrints && averageHours < PrototypeMaxAverageHours) return PrototypeMachine;
        if (s.TopMaterial is { } top && s.FilamentGrams > 0 && top.Grams / s.FilamentGrams >= PuristMinShare
            && s.PrintCount >= PuristMinPrints) return MaterialPurist;
        if (s.DistinctColors >= RainbowMinColors) return RainbowMaker;
        if (s.SuccessRateH2 - s.SuccessRateH1 >= ComebackMinGain) return ComebackKid;
        return Maker;
    }
}
