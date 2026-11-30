using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Email.Templates;
using PrintLogApi.Models;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Email.Campaigns;

/// <summary>
/// "Your 2026 in prints" (spec §12): one email per user with a <see cref="YearRecap"/> snapshot,
/// sent on the configured date (<see cref="CampaignOptions.SendDate"/>, default Dec 15) at
/// <see cref="EmailOptions.LocalSendHour"/> in the user's zone. It counts toward the frequency cap
/// like the monthly recap, under the same preference; <see cref="PrinterSilentCampaign"/> stands
/// aside around it, so the cap does not let a printer alert take its place.
/// </summary>
public sealed class YearRecapCampaign(
    PrintLogContext db,
    IEmailTemplateRenderer renderer,
    IEmailFooterFactory footers,
    EmailLinkBuilder links,
    EmailAssets assets,
    IOptions<EmailOptions> options,
    IOptions<YearRecapOptions> recapOptions) : IEmailCampaign
{
    public const string CampaignName = "year-recap";
    public const string ConnectPath = "/docs/printlog-bridge";
    private const string FooterReason = "You're receiving this because monthly recaps are on for your 3D Print Log account.";

    /// <summary>Dec 15 of the recap year, unless configured.</summary>
    public static DateOnly DefaultSendDate(int year) => new(year, 12, 15);

    private static readonly TimeSpan LifetimeSpan = TimeSpan.FromDays(5);

    /// <summary>The furthest any zone's clock runs ahead of (+14h) or behind (-12h) UTC.</summary>
    private static readonly TimeSpan MaxAheadOfUtc = TimeSpan.FromHours(14);
    private static readonly TimeSpan MaxBehindUtc = TimeSpan.FromHours(12);

    public string Name => CampaignName;

    public int PreferenceSettingTypeId => EmailSettingTypes.MonthlyRecap;

    public bool CountsTowardFrequencyCap => true;

    public bool ExemptFromFrequencyCap => false;

    public TimeSpan Lifetime => LifetimeSpan;

    private int Year => recapOptions.Value.Year;

    private string PeriodKey => Year.ToString(CultureInfo.InvariantCulture);

    public DateOnly SendDate => SendDateFor(options.Value, Year);

    public static DateOnly SendDateFor(EmailOptions options, int year)
        => options.Campaigns.TryGetValue(EmailOptions.CampaignKey(CampaignName), out var c) && c.SendDate is { } date
            ? date
            : DefaultSendDate(year);

    /// <summary>When the email goes to a user in <paramref name="zone"/>.</summary>
    public static DateTimeOffset SendAt(EmailOptions options, int year, TimeZoneInfo zone)
        => EmailTimeZones.AtLocal(SendDateFor(options, year), options.LocalSendHour, zone);

    public async Task<IReadOnlyList<DueEmail>> FindDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        var settings = options.Value;

        // Every zone's send instant lies within these bounds; outside them no query runs, which
        // is every tick but the few around the send date.
        var day = new DateTimeOffset(SendDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddHours(settings.LocalSendHour);
        if (now < day - MaxAheadOfUtc - settings.EvaluatorInterval || now >= day + MaxBehindUtc + Lifetime)
        {
            return [];
        }

        var year = Year;
        var key = PeriodKey;
        var userIds = await db.YearRecaps.AsNoTracking()
            .Where(r => r.Year == year
                && !r.IsWithdrawn
                && r.User.DeactivationDateTime == null
                && !db.EmailOutbox.Any(o => o.UserId == r.UserId && o.Campaign == CampaignName && o.PeriodKey == key))
            .Select(r => r.UserId)
            .ToListAsync(ct);
        if (userIds.Count == 0)
        {
            return [];
        }

        var zones = await EmailUserZones.LoadAsync(db, userIds, ct);
        var due = new List<DueEmail>();
        foreach (var userId in userIds)
        {
            var sendAfter = SendAt(settings, year, EmailTimeZones.For(zones.GetValueOrDefault(userId), settings.DefaultTimeZone));
            if (sendAfter <= now + settings.EvaluatorInterval && sendAfter + Lifetime > now)
            {
                due.Add(new DueEmail(userId, key, sendAfter));
            }
        }

        return due;
    }

    public Task<RenderedEmail?> RenderAsync(EmailOutbox row, CancellationToken ct)
        => int.TryParse(row.PeriodKey, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            ? RenderAsync(row, year, forced: null, ct)
            : Task.FromResult<RenderedEmail?>(null);

    /// <summary>
    /// Renders the user's recap for <paramref name="year"/>; with <paramref name="forced"/>, as
    /// that variant whatever the stats say (the test sends). Links carry the row's period key.
    /// </summary>
    internal async Task<RenderedEmail?> RenderAsync(EmailOutbox row, int year, YearRecapVariant? forced, CancellationToken ct)
    {
        var found = await db.YearRecaps.AsNoTracking()
            .Where(r => r.UserId == row.UserId && r.Year == year && !r.IsWithdrawn)
            .Select(r => new { r.StatsJson, r.PersonaKey, r.User.DisplayName })
            .SingleOrDefaultAsync(ct);
        if (found is null || YearRecapJson.ReadStats(found.StatsJson) is not { PrintCount: > 0 } stats)
        {
            return null;
        }

        // The snapshot can be a day old: a user who has since deleted every print of the year
        // gets nothing rather than a recap of prints that no longer exist.
        var settings = options.Value;
        var zone = EmailTimeZones.For(await EmailUserZones.LoadAsync(db, row.UserId, ct), settings.DefaultTimeZone);
        var (from, to) = YearRecapCalculator.LocalYear(year, zone);
        var userId = row.UserId;
        if (!await db.Prints.AnyAsync(p => p.CreatedById == userId && p.StartDate >= from && p.StartDate < to, ct))
        {
            return null;
        }

        var variant = forced ?? (stats.IsLight ? YearRecapVariant.Light
            : stats.IsQuiet ? YearRecapVariant.Quiet
            : YearRecapVariant.Standard);

        YearRecapCommunityLine? community = null;
        if (variant == YearRecapVariant.Light)
        {
            var json = await db.YearRecapCommunities.AsNoTracking().Where(c => c.Year == year).Select(c => c.StatsJson).SingleOrDefaultAsync(ct);
            if (json is not null && YearRecapJson.ReadCommunity(json) is { EligibleUsers: > 0 } c)
            {
                community = new YearRecapCommunityLine(c.EligibleUsers, c.Prints, c.Hours, c.Kilograms);
            }
        }

        string Link(string path) => links.Web(path, CampaignName, row.PeriodKey);
        var model = new YearRecapEmailModel(
            Name: found.DisplayName,
            Year: year,
            Variant: variant,
            PersonaTitle: PersonaRules.Title(found.PersonaKey, stats.TopMaterial?.Label),
            PersonaImageUrl: assets.Persona(found.PersonaKey),
            PrintCount: stats.PrintCount,
            PrintHours: stats.PrintHours,
            FilamentGrams: stats.FilamentGrams,
            FilamentMeters: stats.FilamentMeters,
            Palette: stats.Palette,
            QuietSinceMonth: variant == YearRecapVariant.Quiet
                ? TimeZoneInfo.ConvertTime(stats.LastPrintAt ?? new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero), zone).ToString("MMMM", CultureInfo.InvariantCulture)
                : null,
            Community: community,
            RecapUrl: Link($"/year/{year.ToString(CultureInfo.InvariantCulture)}"),
            ConnectUrl: variant == YearRecapVariant.Quiet ? Link(ConnectPath) : null);

        var isPro = await db.Subscriptions.AnyAsync(s => s.UserId == row.UserId && s.Status == SubscriptionStatus.Active, ct);
        var (footer, _) = footers.Create(row.UserId, PreferenceSettingTypeId, FooterReason, isPro ? SupporterLine.Thanks : SupporterLine.Ask);
        var (html, text) = await YearRecapTemplates.RenderAsync(renderer, model, footer);
        var exposure = new JsonObject
        {
            ["year"] = year,
            ["variant"] = variant.ToString().ToLowerInvariant(),
            ["persona"] = found.PersonaKey,
            ["printCount"] = stats.PrintCount,
        };

        return new RenderedEmail(YearRecapTemplates.Subject(model), html, text, PreferenceSettingTypeId, exposure);
    }
}
