namespace PrintLogApi.Workspaces;

/// <summary>Builds the <see cref="WorkspaceCaller"/> for a user.</summary>
public interface IWorkspaceCallers
{
    /// <summary>
    /// The caller acting in <paramref name="activeWorkspaceId"/>, or in their personal workspace
    /// when it is null. Throws <see cref="WorkspaceNotFoundException"/> for a workspace the user
    /// is not a member of. Creates the personal workspace if the user has none yet.
    /// </summary>
    Task<WorkspaceCaller> ForUserAsync(long userId, long? activeWorkspaceId, CancellationToken ct);

    /// <summary>Drops the cached memberships; call after any membership of the user changes.</summary>
    Task InvalidateAsync(long userId, CancellationToken ct);
}
