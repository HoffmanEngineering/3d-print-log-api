using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Models;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Email.Campaigns;

/// <summary>
/// Test sends of the year recap (<c>Email:Campaigns:year_recap:TestSend</c>): while on, each
/// allow-listed user with a recap gets the email now, as the configured variant (or their own),
/// under its own period key <c>{year}-test-{variant}-{yyyyMMddHHmm}</c>, at most once an hour per
/// variant. It is a campaign of its own, so the real <see cref="YearRecapCampaign"/> and its
/// <c>2026</c> key are never touched; it neither counts toward nor waits for the frequency cap and
/// skips the holdout, so a test never delays or replaces the real send. Nothing is queued while
/// <see cref="EmailOptions.AllowListUserIds"/> is empty.
/// </summary>
public sealed class YearRecapTestCampaign(
    PrintLogContext db,
    YearRecapCampaign recap,
    IOptions<EmailOptions> options,
    IOptions<YearRecapOptions> recapOptions) : IEmailCampaign
{
    public const string CampaignName = "year-recap-test";
    private const string KeyMarker = "-test-";
    private const string Natural = "natural";

    /// <summary>A test of the same variant is not queued again for this long while test sends stay on.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(1);

    public string Name => CampaignName;

    public int PreferenceSettingTypeId => EmailSettingTypes.MonthlyRecap;

    public bool CountsTowardFrequencyCap => false;

    public bool ExemptFromFrequencyCap => true;

    public bool UsesHoldout => false;

    public TimeSpan Lifetime => TimeSpan.FromDays(1);

    private YearRecapTestSendOptions? TestSend
        => options.Value.Campaigns.TryGetValue(EmailOptions.CampaignKey(YearRecapCampaign.CampaignName), out var c) ? c.TestSend : null;

    public bool IsEnabledIn(EmailOptions settings, bool enabledByDefault) => TestSend is { Enabled: true };

    public static string PeriodKey(int year, YearRecapVariant? variant, DateTimeOffset now)
        => $"{year.ToString(CultureInfo.InvariantCulture)}{KeyMarker}{VariantName(variant)}-{now.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";

    private static string VariantName(YearRecapVariant? variant) => variant?.ToString().ToLowerInvariant() ?? Natural;

    public async Task<IReadOnlyList<DueEmail>> FindDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        var allowList = options.Value.AllowListUserIds;
        if (TestSend is not { Enabled: true } test || allowList.Length == 0)
        {
            return [];
        }

        var year = recapOptions.Value.Year;
        var prefix = $"{year.ToString(CultureInfo.InvariantCulture)}{KeyMarker}{VariantName(test.Variant)}-";
        var since = now - RepeatAfter;
        var userIds = await db.YearRecaps.AsNoTracking()
            .Where(r => r.Year == year && !r.IsWithdrawn && allowList.Contains(r.UserId)
                && !db.EmailOutbox.Any(o => o.UserId == r.UserId && o.Campaign == CampaignName && o.PeriodKey.StartsWith(prefix) && o.CreatedAt >= since))
            .Select(r => r.UserId)
            .ToListAsync(ct);

        var key = PeriodKey(year, test.Variant, now);
        return userIds.Select(id => new DueEmail(id, key, now)).ToList();
    }

    public Task<RenderedEmail?> RenderAsync(EmailOutbox row, CancellationToken ct)
    {
        var parts = row.PeriodKey.Split('-');
        if (parts.Length != 4 || parts[1] != "test"
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year))
        {
            return Task.FromResult<RenderedEmail?>(null);
        }

        YearRecapVariant? forced = null;
        if (parts[2] != Natural)
        {
            if (!Enum.TryParse<YearRecapVariant>(parts[2], ignoreCase: true, out var parsed))
            {
                return Task.FromResult<RenderedEmail?>(null);
            }

            forced = parsed;
        }

        return recap.RenderAsync(row, year, forced, ct);
    }
}
