namespace PrintLogApi.Services;

/// <summary>
/// The single definition of "storage used," per workspace. Enforcement and reported usage both read it, so
/// the number a user is shown is the number they are held to.
/// </summary>
/// <remarks>
/// COUNTED MEDIA CLASSES: print attachments, filament images, printer images.
/// Print images are historically uncounted; fixing that is out of scope, but this is the one
/// place it would be fixed.
/// </remarks>
public interface IMediaStorageQuotaService
{
    /// <summary>The bytes stored in the workspace, wherever they were uploaded from.</summary>
    Task<long> GetUsedBytesAsync(long workspaceId, CancellationToken ct = default);

    /// <summary>
    /// The workspace to measure a resource against: its own, or its owner's personal workspace
    /// while it has none yet (a row the previous app version wrote during a deploy).
    /// </summary>
    Task<long> WorkspaceOfAsync(long? workspaceId, long ownerUserId, CancellationToken ct = default);

    Task EnsureCapacityAsync(long workspaceId, long newBytes, CancellationToken ct = default);
}
