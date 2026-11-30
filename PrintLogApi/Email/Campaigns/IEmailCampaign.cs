using System.Text.Json.Nodes;
using PrintLogApi.Models;

namespace PrintLogApi.Email.Campaigns;

/// <summary>
/// One kind of email. The evaluator asks it who is due; the dispatcher asks it to render a row
/// once every eligibility gate has passed. Each is switched on by
/// <c>Email:Campaigns:&lt;Name&gt;:Enabled</c> (default off).
/// </summary>
public interface IEmailCampaign
{
    /// <summary>Stable id, also the SES tag and utm_campaign, e.g. "monthly-recap".</summary>
    string Name { get; }

    /// <summary>The <see cref="EmailSettingTypes"/> preference that turns this campaign off.</summary>
    int PreferenceSettingTypeId { get; }

    /// <summary>Whether a send of this campaign defers later capped sends (true for all Phase 1 campaigns).</summary>
    bool CountsTowardFrequencyCap { get; }

    /// <summary>Whether this campaign ignores the cap itself (true only for onboarding, whose steps are spaced deliberately).</summary>
    bool ExemptFromFrequencyCap { get; }

    /// <summary>
    /// A security notice about the account (api#287), not engagement mail: it is on unless its
    /// campaign is switched off explicitly, and it ignores the user's email preferences (the
    /// master switch included), the in-app notice gate and the holdout, carries no unsubscribe
    /// header or link, and should neither count toward nor wait for the frequency cap. The
    /// master switch, dry run, the allow-list, the daily cap, verification and the suppression
    /// list (bounces and complaints) still apply.
    /// </summary>
    bool IsSecurityNotice => false;

    /// <summary>
    /// Whether the campaign is switched on. Normally <c>Email:Campaigns:&lt;key&gt;:Enabled</c>;
    /// a campaign with another switch (the year recap's test sends) says so here.
    /// </summary>
    bool IsEnabledIn(EmailOptions settings, bool enabledByDefault) => settings.IsCampaignEnabled(Name, enabledByDefault);

    /// <summary>Whether the holdout applies (it never does to a security notice or a test send).</summary>
    bool UsesHoldout => !IsSecurityNotice;

    /// <summary>How long a queued row stays sendable: <c>ExpiresAt = SendAfter + Lifetime</c>.</summary>
    TimeSpan Lifetime { get; }

    Task<IReadOnlyList<DueEmail>> FindDueAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Builds the email for a row; null when it is no longer relevant (→ Skipped(not-relevant)).</summary>
    Task<RenderedEmail?> RenderAsync(EmailOutbox row, CancellationToken ct);
}

/// <param name="PeriodKey">What makes this send unique for the user, e.g. "2026-11" or "silent:2026-10-02".</param>
public sealed record DueEmail(long UserId, string PeriodKey, DateTimeOffset SendAfter);

/// <param name="UnsubscribeCategory">The <see cref="EmailSettingTypes"/> id the footer and one-click header switch off.</param>
/// <param name="Exposure">What the email is about, persisted to <see cref="EmailOutbox.Exposure"/> for impact analysis.</param>
public sealed record RenderedEmail(string Subject, string Html, string Text, int UnsubscribeCategory, JsonObject Exposure);
