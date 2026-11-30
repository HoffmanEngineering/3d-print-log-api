using System.Globalization;
using System.Text;
using PrintLogApi.Email.Templates;
using PrintLogApi.Email.Templates.YearRecap;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Email.Campaigns;

/// <summary>Which of the three blocks the year recap shows (spec §12.2).</summary>
public enum YearRecapVariant
{
    Standard,

    /// <summary>1–4 prints: one stat line, then the community totals.</summary>
    Light,

    /// <summary>No print in the 60 days before the snapshot: a win-back line and a link to connect a printer.</summary>
    Quiet,
}

/// <summary>What 3D Print Log users made together, for the light variant.</summary>
public sealed record YearRecapCommunityLine(int Makers, double Prints, double Hours, double Kilograms);

/// <summary>Everything the year recap email shows. Numbers come from the user's stored snapshot, the same ones the story page shows.</summary>
/// <param name="QuietSinceMonth">"September"; set for the quiet variant only.</param>
/// <param name="ConnectUrl">The printlog-bridge docs, for the quiet variant only.</param>
public sealed record YearRecapEmailModel(
    string? Name,
    int Year,
    YearRecapVariant Variant,
    string PersonaTitle,
    string PersonaImageUrl,
    int PrintCount,
    double PrintHours,
    double FilamentGrams,
    double FilamentMeters,
    IReadOnlyList<PaletteEntry> Palette,
    string? QuietSinceMonth,
    YearRecapCommunityLine? Community,
    string RecapUrl,
    string? ConnectUrl);

public static class YearRecapTemplates
{
    public const string ConnectLabel = "Connect a printer so prints log themselves";

    public static string CtaLabel(YearRecapEmailModel m) => $"See your {m.Year} in prints";

    public static string Subject(YearRecapEmailModel m) => m.Variant == YearRecapVariant.Light
        ? $"Your {m.Year} in prints, and what 3D Print Log users made together"
        : $"Your {m.Year} in prints: {EmailFormat.Count(m.PrintCount, "print", "prints")}, {HoursPhrase(m.PrintHours)}";

    public static string Headline(YearRecapEmailModel m) => $"Your {m.Year} in prints";

    /// <summary>It goes out in mid-December, so it never says the year is over.</summary>
    public static string Intro(YearRecapEmailModel m) => $"Here's your {m.Year.ToString(CultureInfo.InvariantCulture)} so far. You're {Article(m.PersonaTitle)}.";

    /// <summary>"610 hours", "1 hour", "0 hours": whole hours, spelled out for the subject line.</summary>
    public static string HoursPhrase(double hours)
    {
        var whole = (int)Math.Round(Math.Max(0, hours), MidpointRounding.AwayFromZero);
        return EmailFormat.Count(whole, "hour", "hours");
    }

    /// <summary>The three headline numbers (standard and quiet variants).</summary>
    public static IReadOnlyList<RecapStat> Stats(YearRecapEmailModel m)
    {
        var stats = new List<RecapStat>
        {
            new(m.PrintCount.ToString("N0", CultureInfo.InvariantCulture), m.PrintCount == 1 ? "print" : "prints"),
            new(EmailFormat.Hours(m.PrintHours), "of print time"),
        };
        if (m.FilamentGrams > 0)
        {
            stats.Add(new RecapStat(EmailFormat.Weight(m.FilamentGrams), $"of filament ({Meters(m.FilamentMeters)})"));
        }

        return stats;
    }

    /// <summary>The light variant's one line: "So far in 2026 you've logged 3 prints and 7h of printing."</summary>
    public static string LightLine(YearRecapEmailModel m)
        => $"So far in {m.Year} you've logged {EmailFormat.Count(m.PrintCount, "print", "prints")} and {EmailFormat.Hours(m.PrintHours)} of printing.";

    public static string? CommunityLine(YearRecapEmailModel m) => m.Community is { } c
        ? $"Together, {EmailFormat.Count(c.Makers, "maker", "makers")} logged {EmailFormat.Count((int)c.Prints, "print", "prints")} and {HoursPhrase(c.Hours)} of printing, using {c.Kilograms.ToString("N0", CultureInfo.InvariantCulture)} kg of filament."
        : null;

    public static string? QuietLine(YearRecapEmailModel m)
        => m.Variant == YearRecapVariant.Quiet && m.QuietSinceMonth is { } month ? $"Your printers have been quiet since {month}." : null;

    /// <summary>Each color's share of the strip, in whole percent, at least 4 so a thin color still shows; the last takes the rest.</summary>
    public static IReadOnlyList<(PaletteEntry Entry, int Percent)> PaletteWidths(IReadOnlyList<PaletteEntry> palette)
    {
        var entries = palette.Where(p => p.Grams > 0).ToList();
        if (entries.Count == 0)
        {
            return [];
        }

        var total = entries.Sum(p => p.Grams);
        var widths = entries.Select(p => Math.Max(4, (int)Math.Round(100 * p.Grams / total))).ToList();
        var overflow = widths.Sum() - 100;
        widths[0] -= overflow; // the heaviest color absorbs rounding
        return entries.Zip(widths).ToList();
    }

    public static async Task<(string Html, string Text)> RenderAsync(IEmailTemplateRenderer renderer, YearRecapEmailModel model, EmailFooterModel footer)
    {
        var html = await renderer.RenderAsync<YearRecapEmail>(new Dictionary<string, object?> { ["Model"] = model, ["Footer"] = footer });
        return (html, Text(model, footer));
    }

    public static string Text(YearRecapEmailModel m, EmailFooterModel footer)
    {
        var b = new StringBuilder();
        b.Append(Headline(m)).Append("\n\n");
        b.Append(EmailFormat.Greeting(m.Name)).Append("\n\n");
        b.Append(Intro(m)).Append("\n\n");

        if (m.Variant == YearRecapVariant.Light)
        {
            b.Append(LightLine(m)).Append('\n');
            if (CommunityLine(m) is { } community)
            {
                b.Append('\n').Append(community).Append('\n');
            }
        }
        else
        {
            foreach (var stat in Stats(m))
            {
                b.Append("- ").Append(stat.Value).Append(' ').Append(stat.Label).Append('\n');
            }
        }

        if (m.Palette.Count > 0)
        {
            b.Append("\nYour colors: ")
                .Append(string.Join(", ", m.Palette.Select(p => string.IsNullOrWhiteSpace(p.Name) ? p.Hex : p.Name)))
                .Append('\n');
        }

        if (QuietLine(m) is { } quiet)
        {
            b.Append('\n').Append(quiet).Append('\n');
            if (m.ConnectUrl is { } connect)
            {
                b.Append(ConnectLabel).Append(": ").Append(connect).Append('\n');
            }
        }

        b.Append('\n').Append(CtaLabel(m)).Append(": ").Append(m.RecapUrl).Append('\n');
        return b.Append(OnboardingTemplates.TextFooter(footer)).ToString();
    }

    private static string Meters(double meters)
        => meters >= 1000
            ? $"{(meters / 1000).ToString("0.0", CultureInfo.InvariantCulture)} km"
            : $"{Math.Round(meters, MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.InvariantCulture)} m";

    private static string Article(string title)
        => title.StartsWith("The ", StringComparison.Ordinal) ? $"{char.ToLowerInvariant(title[0])}{title[1..]}"
            : "AEIOU".Contains(char.ToUpperInvariant(title.FirstOrDefault('x'))) ? $"an {title}" : $"a {title}";
}
