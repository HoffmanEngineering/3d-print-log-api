using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

/// <inheritdoc cref="IMediaStorageQuotaService"/>
public class MediaStorageQuotaService(PrintLogContext context) : IMediaStorageQuotaService
{
    public async Task<long> GetUsedBytesAsync(long workspaceId, CancellationToken ct = default)
    {
        // Each class is counted where it lives, through its parent: CreatedById records the
        // uploader, who is not the owner once someone else can add to the workspace.
        var attachmentBytes = await context.PrintAttachments
            .Where(pa => pa.Print.Printer.WorkspaceId == workspaceId)
            .SumAsync(pa => (long?)pa.File.Size, ct) ?? 0L;

        var filamentImageBytes = await context.FilamentImages
            .Where(fi => fi.Filament.WorkspaceId == workspaceId)
            .SumAsync(fi => (long?)fi.File.Size + (fi.ThumbnailFile != null ? fi.ThumbnailFile.Size : 0L), ct) ?? 0L;

        var printerImageBytes = await context.PrinterImages
            .Where(pi => pi.Printer.WorkspaceId == workspaceId)
            .SumAsync(pi => (long?)pi.File.Size + (pi.ThumbnailFile != null ? pi.ThumbnailFile.Size : 0L), ct) ?? 0L;

        return attachmentBytes + filamentImageBytes + printerImageBytes;
    }

    public async Task<long> WorkspaceOfAsync(long? workspaceId, long ownerUserId, CancellationToken ct = default) =>
        workspaceId ?? await PersonalWorkspaces.GetOrCreateAsync(context, ownerUserId, ct);

    /// <summary>
    /// Every workspace is measured against the Pro ceiling. FreeMaxFileStorageBytes governs file
    /// attachments only and is deliberately not applied here.
    /// </summary>
    public async Task EnsureCapacityAsync(long workspaceId, long newBytes, CancellationToken ct = default)
    {
        if (await GetUsedBytesAsync(workspaceId, ct) + newBytes > SubscriptionLimits.ProMaxFileStorageBytes)
            throw new BadRequestException("Storage quota exceeded. Delete files to free up space.");
    }
}
