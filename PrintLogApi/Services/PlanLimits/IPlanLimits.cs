namespace PrintLogApi.Services.PlanLimits;

/// <summary>
/// Which plan applies. Limits on workspace data (images, attachments, storage, webhooks,
/// Spoolman) follow the workspace the data is in; what belongs to the person (the supporter
/// line in email, the billing page) follows the user.
/// </summary>
public interface IPlanLimits
{
    /// <summary>
    /// A personal workspace has its owner's plan. A shared one is Pro while its sponsor is Pro or
    /// its comp has not run out, else Free. A workspace that does not exist is Free.
    /// </summary>
    Task<PlanTier> ForWorkspaceAsync(long workspaceId, CancellationToken ct);

    /// <summary>Pro while the user has an active subscription.</summary>
    Task<PlanTier> ForUserAsync(long userId, CancellationToken ct);

    /// <summary>
    /// The plan for a resource: its workspace's, or its owner's while it has no workspace
    /// yet (a row the previous app version wrote during a deploy, before the catch-up assigned
    /// it, and that owner's personal workspace has the owner's plan anyway).
    /// </summary>
    Task<PlanTier> ForResourceAsync(long? workspaceId, long ownerUserId, CancellationToken ct) =>
        workspaceId is { } id ? ForWorkspaceAsync(id, ct) : ForUserAsync(ownerUserId, ct);
}
