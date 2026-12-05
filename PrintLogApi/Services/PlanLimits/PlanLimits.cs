using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;

namespace PrintLogApi.Services.PlanLimits;

/// <inheritdoc />
public sealed class PlanLimits(PrintLogContext context, TimeProvider timeProvider) : IPlanLimits
{
    public async Task<PlanTier> ForWorkspaceAsync(long workspaceId, CancellationToken ct)
    {
        var workspace = await context.Workspaces
            .Where(w => w.Id == workspaceId)
            .Select(w => new { w.Kind, w.CreatedById, w.SponsorUserId, w.CompedUntil })
            .FirstOrDefaultAsync(ct);
        if (workspace is null)
        {
            return PlanTier.Free;
        }

        if (workspace.Kind == WorkspaceKind.Personal)
        {
            return await ForUserAsync(workspace.CreatedById, ct);
        }

        if (workspace.CompedUntil is { } compedUntil && compedUntil > timeProvider.GetUtcNow())
        {
            return PlanTier.Pro;
        }

        return workspace.SponsorUserId is { } sponsor ? await ForUserAsync(sponsor, ct) : PlanTier.Free;
    }

    public Task<PlanTier> ForUserAsync(long userId, CancellationToken ct) => ForUserAsync(context, userId, ct);

    /// <summary>
    /// The one definition of a user's plan, for code that has a context but builds no
    /// <see cref="IPlanLimits"/> (the email campaigns, which tests construct by hand).
    /// </summary>
    public static async Task<PlanTier> ForUserAsync(PrintLogContext context, long userId, CancellationToken ct) =>
        await context.Subscriptions.AnyAsync(s => s.UserId == userId && s.Status == SubscriptionStatus.Active, ct)
            ? PlanTier.Pro
            : PlanTier.Free;
}
