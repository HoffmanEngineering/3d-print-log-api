using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Email;
using PrintLogApi.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Seo;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.Services;

namespace PrintLogApi.YearRecaps;

/// <summary>
/// Public recaps by slug (spec §8, §10). Every lookup answers null alike for a slug that does not
/// exist and for a recap that is not public, so the endpoints' 404s cannot tell the two apart.
/// Not cached in process, for the reason <see cref="SeoMetadataService"/> gives: the keys are
/// anonymous; the responses are edge-cacheable instead.
/// </summary>
public sealed class PublicYearRecapService(
    PrintLogContext db,
    YearRecapService recaps,
    IOptions<EmailOptions> emailOptions,
    IOptions<YearRecapOptions> recapOptions)
{
    public const string UnnamedMaker = "A 3D Print Log maker";
    public const int SocialWidth = 1200;
    public const int SocialHeight = 630;

    private string Web => emailOptions.Value.WebBaseUrl.TrimEnd('/');

    /// <summary>
    /// The public recap behind <paramref name="slug"/>, or null when missing, private, withdrawn,
    /// its owner is pending deletion, or the feature is off.
    /// </summary>
    internal async Task<PublicRecap?> FindAsync(string? slug, CancellationToken ct)
    {
        if (!recapOptions.Value.Enabled || !IsSlug(slug))
        {
            return null;
        }

        var found = await db.YearRecaps.AsNoTracking()
            .Where(r => r.PublicSlug == slug && r.IsPublic && !r.IsWithdrawn && r.User.DeactivationDateTime == null)
            .Select(r => new { Row = r, r.User.DisplayName, r.User.ViewStatus })
            .SingleOrDefaultAsync(ct);
        if (found is null || YearRecapJson.ReadStats(found.Row.StatsJson) is not { } stats)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(found.DisplayName) ? UnnamedMaker : found.DisplayName.Trim();
        return new PublicRecap(found.Row, stats, name, found.ViewStatus == User.ProfileViewStatus.Public);
    }

    public async Task<PublicYearRecapDto?> GetAsync(string? slug, CancellationToken ct)
    {
        if (await FindAsync(slug, ct) is not { } recap)
        {
            return null;
        }

        var s = recap.Stats;
        var zone = await recaps.ZoneAsync(recap.Row.UserId, ct);
        return new PublicYearRecapDto(
            recap.Row.Year,
            recap.DisplayName,
            recap.Row.PersonaKey,
            s.TopMaterial?.Label,
            s.PrintCount,
            s.PrintHours,
            s.FilamentGrams,
            s.FilamentMeters,
            s.SuccessRate,
            s.BusiestMonth,
            s.Palette,
            s.Badges,
            s.PrintsByMonth,
            await recaps.FeaturedPrintAsync(recap.Row, zone, publicOnly: true, ct),
            recap.Row.Version);
    }

    /// <param name="apiBaseUrl">Absolute base URL of this API, for the social-image URL.</param>
    public async Task<SeoMetadataDto?> SeoAsync(string? slug, string apiBaseUrl, CancellationToken ct)
    {
        if (await FindAsync(slug, ct) is not { } recap)
        {
            return null;
        }

        var s = recap.Stats;
        var year = recap.Row.Year;
        var persona = PersonaRules.Title(recap.Row.PersonaKey, s.TopMaterial?.Label);
        var title = $"{recap.DisplayName}'s {year} in prints";
        var facts = new List<SeoFactDto>
        {
            new() { Label = "Prints", Value = s.PrintCount.ToString("N0", CultureInfo.InvariantCulture) },
            new() { Label = "Print time", Value = EmailFormat.Hours(s.PrintHours) },
        };
        if (s.FilamentGrams > 0)
        {
            facts.Add(new SeoFactDto { Label = "Filament", Value = $"{EmailFormat.Weight(s.FilamentGrams)} ({Meters(s.FilamentMeters)})" });
        }
        facts.Add(new SeoFactDto { Label = "Persona", Value = persona });

        return new SeoMetadataDto
        {
            Type = "recap",
            Title = title + " | " + SeoMetadataService.SiteName,
            Description = SeoMetadataService.Truncate(
                $"{recap.DisplayName} logged {EmailFormat.Count(s.PrintCount, "print", "prints")} and {EmailFormat.Hours(s.PrintHours)} of printing in {year}. {persona}."),
            CanonicalUrl = $"{Web}/recap/{year}/{recap.Row.PublicSlug}",
            Image = new SeoImageDto
            {
                Url = $"{apiBaseUrl}{SocialImagePath(recap.Row.PublicSlug!)}?v={recap.Row.Version}",
                Width = SocialWidth,
                Height = SocialHeight,
                Alt = title,
            },
            Author = new SeoAuthorDto
            {
                Name = recap.DisplayName,
                Url = recap.ProfileIsPublic ? $"{Web}/users/{recap.Row.UserId}" : null,
            },
            UpdatedAt = recap.Row.ComputedAt.ToUniversalTime(),
            Facts = facts,
        };
    }

    public static string SocialImagePath(string slug) => $"/api/YearRecaps/public/{slug}/social-image";

    private static string Meters(double meters)
        => meters >= 1000
            ? $"{(meters / 1000).ToString("0.0", CultureInfo.InvariantCulture)} km"
            : $"{Math.Round(meters).ToString("N0", CultureInfo.InvariantCulture)} m";

    private static bool IsSlug(string? slug)
        => slug is { Length: YearRecapService.SlugLength } && slug.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');

    internal sealed record PublicRecap(YearRecap Row, YearRecapStats Stats, string DisplayName, bool ProfileIsPublic);
}
