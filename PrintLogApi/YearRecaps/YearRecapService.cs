using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Email;
using PrintLogApi.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.Services;

namespace PrintLogApi.YearRecaps;

public enum FeaturedPrintResult
{
    Updated,
    NotFound,
    Invalid,
}

/// <summary>
/// The signed-in user's recap (spec §8): read (computed on the first visit), the print of the
/// year, and the public toggle. Nothing here reads another user's data: every query is keyed by
/// the caller's id.
/// </summary>
public sealed class YearRecapService(
    PrintLogContext db,
    YearRecapSnapshotService snapshots,
    IOptions<YearRecapOptions> options,
    IOptions<EmailOptions> emailOptions,
    TimeProvider timeProvider)
{
    public const int SlugLength = 10;
    private const string SlugAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    public async Task<YearRecapDto?> GetAsync(long userId, int year, CancellationToken ct)
    {
        var row = await LoadOrComputeAsync(userId, year, timeProvider.GetUtcNow(), ct);
        if (row is null || YearRecapJson.ReadStats(row.StatsJson) is not { } stats)
        {
            return null;
        }

        var zone = await ZoneAsync(userId, ct);
        var communityJson = await db.YearRecapCommunities.AsNoTracking()
            .Where(c => c.Year == year)
            .Select(c => c.StatsJson)
            .SingleOrDefaultAsync(ct);

        return new YearRecapDto(
            year,
            stats,
            row.PersonaKey,
            communityJson is null ? null : YearRecapJson.ReadCommunity(communityJson),
            row.IsFinal,
            row.ComputedAt,
            row.IsPublic,
            PublicUrl(row),
            await FeaturedPrintAsync(row, zone, publicOnly: false, ct),
            row.Version);
    }

    public async Task<FeaturedPrintResult> SetFeaturedPrintAsync(long userId, int year, long? printId, CancellationToken ct)
    {
        var row = await LoadOrComputeAsync(userId, year, timeProvider.GetUtcNow(), ct);
        if (row is null)
        {
            return FeaturedPrintResult.NotFound;
        }

        if (printId is { } id)
        {
            var (from, to) = YearRecapCalculator.LocalYear(year, await ZoneAsync(userId, ct));
            var inYear = await db.Prints.AnyAsync(p => p.Id == id && p.CreatedById == userId && p.StartDate >= from && p.StartDate < to, ct);
            if (!inYear)
            {
                return FeaturedPrintResult.Invalid;
            }
        }

        if (row.FeaturedPrintId != printId)
        {
            row.FeaturedPrintId = printId;
            row.Version++;
            await db.SaveChangesAsync(ct);
        }

        return FeaturedPrintResult.Updated;
    }

    /// <summary>Publishes or hides the recap. The slug is made on first publish and kept, so publishing again restores the old link. Null when there is no recap.</summary>
    public async Task<RecapVisibilityDto?> SetVisibilityAsync(long userId, int year, bool isPublic, CancellationToken ct)
    {
        var row = await LoadOrComputeAsync(userId, year, timeProvider.GetUtcNow(), ct);
        if (row is null)
        {
            return null;
        }

        row.IsPublic = isPublic;
        if (isPublic && row.PublicSlug is null)
        {
            for (var attempt = 0; ; attempt++)
            {
                row.PublicSlug = NewSlug();
                try
                {
                    await db.SaveChangesAsync(ct);
                    break;
                }
                catch (DbUpdateException) when (attempt < 4)
                {
                    // 36^10 slugs make a collision rare enough that retrying beats checking first.
                }
            }
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        return new RecapVisibilityDto(PublicUrl(row));
    }

    /// <summary>
    /// The stored snapshot, else (for the configured year only) one computed now. Tracked, so the
    /// write endpoints can change it.
    /// </summary>
    /// <summary>
    /// The caller's row for <paramref name="year"/>: null while the feature is off, for a withdrawn
    /// row, or when there is none. Only the configured year is computed (or refreshed) on request.
    /// </summary>
    internal async Task<YearRecap?> LoadOrComputeAsync(long userId, int year, DateTimeOffset now, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return null;
        }

        if (year != settings.Year)
        {
            return await db.YearRecaps.SingleOrDefaultAsync(r => r.UserId == userId && r.Year == year && !r.IsWithdrawn, ct);
        }

        return await snapshots.ComputeOneAsync(userId, year, now, ct);
    }

    public string? PublicUrl(YearRecap row)
        => row.IsPublic && row.PublicSlug is not null
            ? $"{emailOptions.Value.WebBaseUrl.TrimEnd('/')}/recap/{row.Year}/{row.PublicSlug}"
            : null;

    public async Task<TimeZoneInfo> ZoneAsync(long userId, CancellationToken ct)
        => EmailTimeZones.For(await EmailUserZones.LoadAsync(db, userId, ct), emailOptions.Value.DefaultTimeZone);

    /// <summary>
    /// The print of the year (spec §7): the user's pick while it is still theirs and in the year,
    /// else the longest successful print with a photo, else none. With <paramref name="publicOnly"/>,
    /// a print that is not Public is dropped rather than replaced, and the card shows no photo.
    /// </summary>
    public async Task<RecapFeaturedPrint?> FeaturedPrintAsync(YearRecap row, TimeZoneInfo zone, bool publicOnly, CancellationToken ct)
        => (await FeaturedAsync(row, zone, publicOnly, ct))?.Dto;

    internal async Task<FeaturedCandidate?> FeaturedAsync(YearRecap row, TimeZoneInfo zone, bool publicOnly, CancellationToken ct)
    {
        var (from, to) = YearRecapCalculator.LocalYear(row.Year, zone);
        var userId = row.UserId;
        var inYear = db.Prints.AsNoTracking().Where(p => p.CreatedById == userId && p.StartDate >= from && p.StartDate < to);

        Candidate? picked = null;
        if (row.FeaturedPrintId is { } id)
        {
            picked = await Project(inYear.Where(p => p.Id == id)).FirstOrDefaultAsync(ct);
        }

        var isDefault = picked is null;
        picked ??= await Project(inYear
                .Where(p => p.Status == Print.PrintStatus.Success && p.Images!.Any())
                .OrderByDescending(PrintMetrics.DurationSecondsExpr)
                .ThenBy(p => p.Id))
            .FirstOrDefaultAsync(ct);

        if (picked is null || (publicOnly && picked.ViewStatus != Print.PrintViewStatus.Public))
        {
            return null;
        }

        var isPublic = picked.ViewStatus == Print.PrintViewStatus.Public;
        return new FeaturedCandidate(
            new RecapFeaturedPrint(
                picked.Id,
                picked.Title,
                picked.ImageId is { } imageId ? ImageUrls.PrintThumbnail(picked.Id, imageId) : null,
                isPublic,
                isDefault),
            picked.ImageId);
    }

    private static IQueryable<Candidate> Project(IQueryable<Print> prints)
        => prints.Select(p => new Candidate(
            p.Id,
            p.Title,
            p.ViewStatus,
            p.Images!.OrderByDescending(i => i.IsDefault).ThenBy(i => i.DisplayOrder).ThenBy(i => i.Id).Select(i => (int?)i.Id).FirstOrDefault()));

    private static string NewSlug() => RandomNumberGenerator.GetString(SlugAlphabet, SlugLength);

    private sealed record Candidate(long Id, string? Title, Print.PrintViewStatus ViewStatus, int? ImageId);

    internal sealed record FeaturedCandidate(RecapFeaturedPrint Dto, int? ImageId);
}
