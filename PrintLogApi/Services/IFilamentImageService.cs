using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

/// <summary>
/// CRUD over <see cref="FilamentImage"/>. A spool outside the caller's workspaces is reported
/// as missing rather than forbidden, so the API is not an existence oracle; a spool in one of
/// them whose role there cannot edit spools throws <see cref="Exceptions.ForbiddenException"/>.
/// </summary>
public interface IFilamentImageService
{
    Task<FilamentImage> AddImageAsync(Guid filamentId, Stream content, WorkspaceCaller caller, CancellationToken ct = default);

    Task DeleteImageAsync(Guid filamentId, int imageId, WorkspaceCaller caller, CancellationToken ct = default);

    Task ReorderImagesAsync(Guid filamentId, IList<int> orderedImageIds, WorkspaceCaller caller, CancellationToken ct = default);

    Task SetDefaultImageAsync(Guid filamentId, int imageId, WorkspaceCaller caller, CancellationToken ct = default);
}
