using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Print;
using FileModel = PrintLogApi.Models.File;
using PrintLogApi.Services.PlanLimits;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

public class FileAttachmentService(
    PrintLogContext context,
    IMediaStorageQuotaService quota,
    IBlobStorageService blobStorageService,
    IPlanLimits planLimits,
    IWorkspaceCallers workspaceCallers,
    IWorkspaceAccess workspaceAccess) : IFileAttachmentService
{
    private const string AttachmentContainer = "printattachments";
    private const long MaxFileSizeBytes = 200L * 1024 * 1024; // 200MB
    // Model files, and an MP4 video: the print's timelapse, which printlog-bridge attaches from
    // moonraker-timelapse (printlog-bridge#42).
    private static readonly string[] AllowedExtensions = { ".gcode", ".stl", ".3mf", ".obj", ".mp4" };

    public async Task<GetUploadUrlResponse> GetUploadUrlAsync(long printId, long userId, GetUploadUrlRequest request)
    {
        var print = await context.Prints.FindAsync(printId)
            ?? throw new NotFoundException($"Print {printId} not found.");

        await AssertCanEditAsync(print, userId);

        var plan = await AssertProAsync(print);
        await AssertFileQuotaAsync(printId, plan, request.SizeBytes);
        AssertAllowedExtension(request.FileName);

        var blobName = $"{printId}/{Guid.NewGuid()}{GetExtension(request.FileName)}";
        var sasUri = await blobStorageService.GenerateSasUploadUrlAsync(
            AttachmentContainer, blobName, TimeSpan.FromMinutes(15));

        return new GetUploadUrlResponse
        {
            SasUrl = sasUri.ToString(),
            BlobPath = $"{AttachmentContainer}/{blobName}",
        };
    }

    public async Task<PrintAttachmentDto> ConfirmUploadAsync(long printId, long userId, ConfirmUploadRequest request)
    {
        var print = await context.Prints.FindAsync(printId)
            ?? throw new NotFoundException($"Print {printId} not found.");

        await AssertCanEditAsync(print, userId);

        var plan = await AssertProAsync(print);

        // The client wrote the blob itself through a SAS URL, which can bound neither its size nor
        // stop it being confirmed twice, so nothing in the request is taken on trust. The path must
        // be one GetUploadUrlAsync issues for THIS print ("printattachments/{printId}/{guid}{ext}"),
        // the file name must carry that same allowed extension, and the size recorded is the
        // blob's own. None of these failures deletes the blob: a path that fails them may be
        // another print's file, or one already attached.
        var blobName = ParseIssuedBlobName(printId, request.BlobPath);
        AssertAllowedExtension(request.FileName);
        if (!string.Equals(GetExtension(request.FileName), GetExtension(blobName), StringComparison.OrdinalIgnoreCase))
            throw new BadRequestException("The file name's type does not match the uploaded file.");

        if (await context.Files.AnyAsync(f => f.Path == request.BlobPath))
            throw new BadRequestException("This file has already been attached.");

        var sizeBytes = await blobStorageService.GetBlobLengthAsync(AttachmentContainer, blobName)
            ?? throw new BadRequestException("The file was not uploaded.");

        // The blob is this print's, issued by upload-url and attached to nothing, so one that
        // breaks a limit is deleted rather than left to count against nothing.
        try
        {
            await AssertFileQuotaAsync(printId, plan, sizeBytes);
        }
        catch (BadRequestException)
        {
            await blobStorageService.DeleteBlobAsync(AttachmentContainer, blobName);
            throw;
        }

        var fileId = Guid.NewGuid();
        var file = new FileModel
        {
            Id = fileId,
            Path = request.BlobPath,
            Size = sizeBytes,
            CreatedById = userId,
            UpdatedById = userId,
        };
        context.Files.Add(file);

        var displayOrder = await context.PrintAttachments
            .Where(pa => pa.PrintId == printId)
            .CountAsync();

        var attachment = new PrintAttachment
        {
            PrintId = printId,
            FileId = fileId,
            OriginalFileName = request.FileName!,
            ContentType = request.ContentType!,
            DisplayOrder = displayOrder,
            CreatedById = userId,
            UpdatedById = userId,
        };
        context.PrintAttachments.Add(attachment);
        await context.SaveChangesAsync();

        return new PrintAttachmentDto
        {
            Id = attachment.Id,
            OriginalFileName = attachment.OriginalFileName,
            SizeBytes = file.Size,
            ContentType = attachment.ContentType,
            DisplayOrder = attachment.DisplayOrder,
        };
    }

    public async Task<IEnumerable<PrintAttachmentDto>> GetFilesAsync(long printId)
    {
        return await context.PrintAttachments
            .Where(pa => pa.PrintId == printId)
            .OrderBy(pa => pa.DisplayOrder)
            .Select(pa => new PrintAttachmentDto
            {
                Id = pa.Id,
                OriginalFileName = pa.OriginalFileName,
                SizeBytes = pa.File.Size,
                ContentType = pa.ContentType,
                DisplayOrder = pa.DisplayOrder,
            })
            .ToListAsync();
    }

    public async Task<GetDownloadUrlResponse> GetDownloadUrlAsync(long printId, long fileId, long? userId)
    {
        var attachment = await context.PrintAttachments
            .Include(pa => pa.File)
            .Include(pa => pa.Print)
                .ThenInclude(p => p.Printer)
            .Where(pa => pa.Id == fileId && pa.PrintId == printId)
            .SingleOrDefaultAsync()
            ?? throw new NotFoundException($"File {fileId} not found on print {printId}.");

        // Allow download if: a member of the print's workspace, or AllowFileDownloads is true
        bool isOwner = userId is { } viewerId
            && (await workspaceCallers.ForUserAsync(viewerId, null, CancellationToken.None)).IsMember(attachment.Print.Printer.WorkspaceId);

        // Private prints are only accessible to their workspace's members
        if (attachment.Print.ViewStatus == Print.PrintViewStatus.Private && !isOwner)
            throw new ForbiddenException("This print is private.");

        // For non-private prints, check AllowFileDownloads
        if (!isOwner && !attachment.Print.AllowFileDownloads)
            throw new ForbiddenException("File downloads are not enabled for this print.");

        var blobPathParts = attachment.File.Path!.Split('/', 2);
        if (blobPathParts.Length != 2)
            throw new InvalidOperationException($"Stored blob path is invalid: {attachment.File.Path}");
        var expiresIn = TimeSpan.FromHours(1);
        var sasUri = await blobStorageService.GenerateSasDownloadUrlAsync(
            blobPathParts[0],
            blobPathParts[1],
            attachment.ContentType,
            attachment.OriginalFileName,
            expiresIn);

        return new GetDownloadUrlResponse
        {
            Url = sasUri.ToString(),
            ExpiresAt = DateTimeOffset.UtcNow.Add(expiresIn),
        };
    }

    public async Task DeleteFileAsync(long printId, long fileId, long userId)
    {
        var attachment = await context.PrintAttachments
            .Include(pa => pa.File)
            .Include(pa => pa.Print)
            .Where(pa => pa.Id == fileId && pa.PrintId == printId)
            .SingleOrDefaultAsync()
            ?? throw new NotFoundException($"File {fileId} not found on print {printId}.");

        // Removing a file is an edit to the print, under the same rule as editing it.
        await AssertCanEditAsync(attachment.Print, userId);

        context.PrintAttachments.Remove(attachment);
        context.Files.Remove(attachment.File);
        await context.SaveChangesAsync();

        // Note: blob is left in Azure storage (orphaned blobs cleaned up by a separate job or policy).
        // This matches the existing PrintImage deletion behavior.
    }

    // ── Private helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Attaching or removing a file edits the print: EditOwnPrint on one's own print,
    /// EditAnyPrint on any, in the print's workspace (its printer's).
    /// </summary>
    private async Task AssertCanEditAsync(Print print, long userId)
    {
        var workspaceId = await context.Printers
            .Where(p => p.Id == print.PrinterId)
            .Select(p => p.WorkspaceId)
            .FirstOrDefaultAsync();
        var caller = await workspaceCallers.ForUserAsync(userId, null, CancellationToken.None);
        if (!workspaceAccess.CanEdit(caller, workspaceId, print.CreatedById, WorkspaceAction.EditOwnPrint, WorkspaceAction.EditAnyPrint))
            throw new ForbiddenException("You cannot change this print's files.");
    }

    /// <summary>The plan of the print's workspace, and the workspace whose storage it uses.</summary>
    private sealed record AttachmentPlan(PlanLimitValues Limits, long WorkspaceId);

    /// <summary>
    /// Attachments follow the plan of the workspace the print's printer is in (spec section 8), so
    /// a Free member of a sponsored workspace may attach files there and a Pro member of an
    /// unsponsored one may not.
    /// </summary>
    private async Task<AttachmentPlan> AssertProAsync(Print print)
    {
        var printer = await context.Printers
            .Where(p => p.Id == print.PrinterId)
            .Select(p => new { p.WorkspaceId, p.UserId })
            .SingleAsync();

        var limits = PlanLimitValues.For(await planLimits.ForResourceAsync(printer.WorkspaceId, printer.UserId, CancellationToken.None));
        if (limits.MaxFilesPerPrint <= 0)
            throw new ForbiddenException("File attachments require a Pro subscription.");

        return new AttachmentPlan(limits, await quota.WorkspaceOfAsync(printer.WorkspaceId, printer.UserId));
    }

    private async Task AssertFileQuotaAsync(long printId, AttachmentPlan plan, long newFileSizeBytes)
    {
        // Per-print file count limit
        var fileCount = await context.PrintAttachments
            .Where(pa => pa.PrintId == printId)
            .CountAsync();

        if (fileCount >= plan.Limits.MaxFilesPerPrint)
            throw new BadRequestException($"Maximum of {plan.Limits.MaxFilesPerPrint} files per print allowed.");

        // Per-workspace storage quota. The per-print FILE COUNT ceiling above is
        // attachment-specific and stays here; the byte figure comes from the shared
        // calculator so it matches what the user is shown and what images are held to.
        var usedBytes = await quota.GetUsedBytesAsync(plan.WorkspaceId);

        if (usedBytes + newFileSizeBytes > plan.Limits.MaxFileStorageBytes)
            throw new BadRequestException("Storage quota exceeded. Delete files to free up space.");

        // Per-file size limit (also validated client-side and in the DTO range attribute)
        if (newFileSizeBytes > MaxFileSizeBytes)
            throw new BadRequestException("File size exceeds the 200MB limit.");
    }

    /// <summary>
    /// The blob name (within the container) of a path GetUploadUrlAsync issued for this print:
    /// "printattachments/{printId}/{guid}{ext}", the GUID in its default form and the extension
    /// an allowed one, in whatever case the uploaded file name used. Anything else is a 400.
    /// </summary>
    private static string ParseIssuedBlobName(long printId, string? blobPath)
    {
        var prefix = $"{AttachmentContainer}/{printId}/";
        if (blobPath is null || !blobPath.StartsWith(prefix, StringComparison.Ordinal))
            throw new BadRequestException("Invalid blob path.");

        var name = blobPath[prefix.Length..];
        var ext = GetExtension(name);
        // Length too: Guid parsing forgives surrounding whitespace, which the issued name never has.
        if (ext.Length == 0
            || name.Length - ext.Length != 36
            || !Array.Exists(AllowedExtensions, e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase))
            || !Guid.TryParseExact(name[..^ext.Length], "D", out _))
            throw new BadRequestException("Invalid blob path.");

        return $"{printId}/{name}";
    }

    private static void AssertAllowedExtension(string? fileName)
    {
        var ext = GetExtension(fileName).ToLowerInvariant();
        if (!Array.Exists(AllowedExtensions, e => e == ext))
            throw new BadRequestException(
                $"File type '{ext}' is not supported. Allowed: {string.Join(", ", AllowedExtensions)}");
    }

    private static string GetExtension(string? fileName)
        => System.IO.Path.GetExtension(fileName) ?? string.Empty;
}
