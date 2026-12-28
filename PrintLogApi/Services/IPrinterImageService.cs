using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

/// <summary>
/// CRUD over <see cref="PrinterImage"/>. Access comes from the printer's workspace - never
/// <c>PrinterImage.CreatedById</c>, which records the uploader. A printer outside the caller's
/// workspaces is reported as missing (<see cref="Exceptions.DoesNotExistException"/>), so these
/// endpoints are not an existence oracle; a member whose role cannot manage printers gets
/// <see cref="Exceptions.ForbiddenException"/>.
/// </summary>
public interface IPrinterImageService
{
    Task<PrinterImage> AddImageAsync(long printerId, Stream content, WorkspaceCaller caller, CancellationToken ct = default);

    Task DeleteImageAsync(long printerId, int imageId, WorkspaceCaller caller, CancellationToken ct = default);

    Task ReorderImagesAsync(long printerId, IList<int> orderedImageIds, WorkspaceCaller caller, CancellationToken ct = default);

    Task SetDefaultImageAsync(long printerId, int imageId, WorkspaceCaller caller, CancellationToken ct = default);
}
