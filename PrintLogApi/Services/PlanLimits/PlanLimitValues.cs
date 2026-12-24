using PrintLogApi.Models;

namespace PrintLogApi.Services.PlanLimits;

/// <summary>The caps a plan tier allows, from <see cref="SubscriptionLimits"/>.</summary>
public sealed record PlanLimitValues(int MaxImages, int MaxFilesPerPrint, long MaxFileStorageBytes, int MaxWebhooks)
{
    private static readonly PlanLimitValues Free = new(
        SubscriptionLimits.FreeMaxImages,
        SubscriptionLimits.FreeMaxFilesPerPrint,
        SubscriptionLimits.FreeMaxFileStorageBytes,
        SubscriptionLimits.FreeMaxWebhooks);

    private static readonly PlanLimitValues Pro = new(
        SubscriptionLimits.ProMaxImages,
        SubscriptionLimits.ProMaxFilesPerPrint,
        SubscriptionLimits.ProMaxFileStorageBytes,
        SubscriptionLimits.ProMaxWebhooks);

    public static PlanLimitValues For(PlanTier tier) => tier == PlanTier.Pro ? Pro : Free;
}
