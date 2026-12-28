using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Services.PlanLimits;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

public class FilamentImageService(
    PrintLogContext context,
    IBlobStorageService blobStorage,
    IImageProcessingService imageProcessing,
    IMediaStorageQuotaService quota,
    IPlanLimits planLimits,
    IWorkspaceAccess workspaceAccess) : IFilamentImageService
{
    /// <summary>
    /// The spool, when it is in one of the caller's workspaces (else <see cref="DoesNotExistException"/>,
    /// as today for another user's spool) and their role there may edit spools (else
    /// <see cref="ForbiddenException"/>).
    /// </summary>
    private async Task<(long? WorkspaceId, long CreatedById)> RequireEditableSpoolAsync(
        Guid filamentId, WorkspaceCaller caller, CancellationToken ct)
    {
        var filament = await context.Filaments
                .InWorkspaces(caller.WorkspaceIds)
                .Where(f => f.Id == filamentId)
                .Select(f => new { f.WorkspaceId, f.CreatedById })
                .FirstOrDefaultAsync(ct)
            ?? throw new DoesNotExistException();

        if (!workspaceAccess.Can(caller, filament.WorkspaceId, WorkspaceAction.EditSpool))
            throw new ForbiddenException("Your role in this workspace cannot change spool images.");

        return (filament.WorkspaceId, filament.CreatedById);
    }

    public async Task<FilamentImage> AddImageAsync(
        Guid filamentId, Stream content, WorkspaceCaller caller, CancellationToken ct = default)
    {
        var userId = caller.UserId;
        var filament = await RequireEditableSpoolAsync(filamentId, caller, ct);

        // The spool's workspace decides both the cap and the quota (spec section 8).
        var maxImages = PlanLimitValues.For(await planLimits.ForResourceAsync(filament.WorkspaceId, filament.CreatedById, ct)).MaxImages;
        var workspaceId = await quota.WorkspaceOfAsync(filament.WorkspaceId, filament.CreatedById, ct);

        // Decode BEFORE touching storage: an invalid upload must not create blobs.
        var processed = await imageProcessing.ProcessAsync(content, ct);

        // Account-wide byte quota. A per-filament cap alone bounds nothing, because nothing
        // caps how many filaments a user creates. The calculation lives in one service so
        // enforcement and the usage figure the user is shown cannot drift apart.
        var newBytes = processed.Original.LongLength + (processed.Thumbnail?.LongLength ?? 0);
        await quota.EnsureCapacityAsync(workspaceId, newBytes, ct);

        // SqlServerRetryingExecutionStrategy forbids user-initiated transactions unless they run
        // inside an execution strategy, so the whole tx is the retriable unit. The integration
        // suite runs on SQLite, whose strategy permits them, so omitting this fails only against
        // SQL Server - which is every real environment.
        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            // Blobs are written before the transaction commits and are not covered by its
            // rollback, so anything already uploaded has to be cleaned up by hand if the
            // database work then fails. Without this a failed or cancelled upload leaves bytes
            // in the container that no row references and no quota counts.
            //
            // Declared per attempt, so a retried attempt cleans up only the blobs it wrote.
            var uploadedBlobNames = new List<string>();

            try
            {
                var existingCount = await context.FilamentImages
                    .CountAsync(fi => fi.FilamentId == filamentId, ct);

                if (existingCount >= maxImages)
                    throw new ArgumentException($"Maximum of {maxImages} images per filament allowed");

                var originalFile = await UploadAndRecordAsync(
                    processed.Original, ImageContentTypes.ExtensionFor(processed.ContentType), userId, uploadedBlobNames, ct);
                var thumbnailFile = processed.Thumbnail is null
                    ? null
                    : await UploadAndRecordAsync(
                        processed.Thumbnail, ".webp", userId, uploadedBlobNames, ct);

                await context.SaveChangesAsync(ct);

                var image = new FilamentImage
                {
                    FilamentId = filamentId,
                    FileId = originalFile.Id,
                    ThumbnailFileId = thumbnailFile?.Id,
                    ContentType = processed.ContentType,
                    IsDefault = existingCount == 0,
                    DisplayOrder = existingCount,
                    CreatedById = userId,
                    UpdatedById = userId
                };
                context.FilamentImages.Add(image);

                try
                {
                    await context.SaveChangesAsync(ct);
                }
                catch (DbUpdateException) when (image.IsDefault)
                {
                    // A transaction at the default isolation level does NOT serialize the two
                    // CountAsync calls, so two concurrent first uploads can both read zero. The
                    // filtered unique index rejects the loser; demote and retry once rather
                    // than surfacing a 500.
                    image.IsDefault = false;
                    image.DisplayOrder = await context.FilamentImages
                        .CountAsync(fi => fi.FilamentId == filamentId, ct);
                    await context.SaveChangesAsync(ct);
                }

                await transaction.CommitAsync(ct);
                return image;
            }
            catch
            {
                await DeleteUploadedBlobsAsync(uploadedBlobNames);
                throw;
            }
        });
    }

    /// <summary>
    /// Best-effort cleanup of blobs written for an upload that then failed. Deliberately
    /// swallows its own failures and takes no cancellation token: it runs on the way out of a
    /// failed request, frequently a cancelled one, and a throw here would replace the real
    /// exception with a less useful one. The worst case is the orphaned blob we already
    /// tolerate on the delete path.
    /// </summary>
    private async Task DeleteUploadedBlobsAsync(List<string> blobNames)
    {
        foreach (var name in blobNames)
        {
            try
            {
                await blobStorage.DeleteBlobAsync(BlobContainers.FilamentImages, name);
            }
            catch
            {
                // Intentionally ignored - see the summary above.
            }
        }
    }

    public async Task DeleteImageAsync(
        Guid filamentId, int imageId, WorkspaceCaller caller, CancellationToken ct = default)
    {
        await RequireEditableSpoolAsync(filamentId, caller, ct);

        var image = await context.FilamentImages
            .Include(fi => fi.File)
            .Include(fi => fi.ThumbnailFile)
            .FirstOrDefaultAsync(fi => fi.FilamentId == filamentId
                                    && fi.Id == imageId, ct)
            ?? throw new DoesNotExistException();

        var blobNames = new[] { image.File?.Path, image.ThumbnailFile?.Path }
            .Where(p => p is not null)
            .Select(p => Path.GetFileName(p)!)
            .ToList();

        var wasDefault = image.IsDefault;

        // Removal and promotion are two saves, because the filtered unique index would
        // reject an intermediate state with two defaults. One transaction around both keeps
        // them atomic anyway: without it, a failure in between leaves a non-empty filament
        // with no default at all.
        // See AddImageAsync: the retrying execution strategy owns the transaction.
        var strategy = context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            context.FilamentImages.Remove(image);
            if (image.File is not null) context.Files.Remove(image.File);
            if (image.ThumbnailFile is not null) context.Files.Remove(image.ThumbnailFile);

            await context.SaveChangesAsync(ct);

            if (wasDefault)
            {
                // Read after the delete is applied, so the old default is already gone.
                var next = await context.FilamentImages
                    .Where(fi => fi.FilamentId == filamentId)
                    .OrderBy(fi => fi.DisplayOrder).ThenBy(fi => fi.Id)
                    .FirstOrDefaultAsync(ct);
                if (next is not null)
                {
                    next.IsDefault = true;
                    await context.SaveChangesAsync(ct);
                }
            }

            await transaction.CommitAsync(ct);
        });

        // Blobs LAST. ProjectService deletes them first, so a failed SaveChangesAsync
        // there leaves a row pointing at destroyed bytes. This ordering fails toward an
        // orphaned blob (wasted storage) instead of a broken record.
        foreach (var name in blobNames)
            await blobStorage.DeleteBlobAsync(BlobContainers.FilamentImages, name);
    }

    public async Task ReorderImagesAsync(
        Guid filamentId, IList<int> orderedImageIds, WorkspaceCaller caller, CancellationToken ct = default)
    {
        try
        {
            await RequireEditableSpoolAsync(filamentId, caller, ct);
        }
        catch (DoesNotExistException)
        {
            // A spool outside the caller's workspaces has, to them, no images: the mismatch
            // below has always been this endpoint's answer (400), so Phase 0 keeps it.
            throw new ArgumentException("Image IDs do not match filament images");
        }

        var images = await context.FilamentImages
            .Where(fi => fi.FilamentId == filamentId)
            .ToListAsync(ct);

        // Exact-set validation, matching the print endpoint. ProjectService silently
        // ignores unknown IDs and accepts partial lists, which hides client bugs.
        var supplied = orderedImageIds?.ToList() ?? [];
        if (supplied.Count == 0
            || supplied.Count != supplied.Distinct().Count()
            || supplied.Count != images.Count
            || !supplied.OrderBy(i => i).SequenceEqual(images.Select(i => i.Id).OrderBy(i => i)))
        {
            throw new ArgumentException("Image IDs do not match filament images");
        }

        for (var i = 0; i < supplied.Count; i++)
            images.First(im => im.Id == supplied[i]).DisplayOrder = i;

        await context.SaveChangesAsync(ct);
    }

    public async Task SetDefaultImageAsync(
        Guid filamentId, int imageId, WorkspaceCaller caller, CancellationToken ct = default)
    {
        await RequireEditableSpoolAsync(filamentId, caller, ct);

        var owns = await context.FilamentImages.AnyAsync(
            fi => fi.FilamentId == filamentId && fi.Id == imageId, ct);
        if (!owns) throw new DoesNotExistException();

        // One statement, so the filtered unique index never observes two defaults.
        // Clearing and setting via separate tracked updates in a single SaveChangesAsync
        // is NOT safe here: EF does not guarantee the clear is emitted first.
        await context.FilamentImages
            .Where(fi => fi.FilamentId == filamentId)
            .ExecuteUpdateAsync(s => s.SetProperty(fi => fi.IsDefault, fi => fi.Id == imageId), ct);

        // ExecuteUpdateAsync goes straight to the database and does not notify the change
        // tracker, so anything already loaded in this scope still carries the old flag and
        // a re-read in the same request would serve it. Reconcile the tracked copies.
        // Materialized before the loop: writing to a tracked entity mutates the change
        // tracker, and enumerating Entries() lazily while doing so throws.
        var tracked = context.ChangeTracker.Entries<FilamentImage>()
            .Where(e => e.Entity.FilamentId == filamentId)
            .ToList();

        foreach (var entry in tracked)
        {
            var isDefault = entry.Entity.Id == imageId;
            var property = entry.Property(fi => fi.IsDefault);

            // OriginalValue must move with CurrentValue. Setting IsModified = false alone
            // resets the current value BACK to the original, silently undoing the fix.
            property.OriginalValue = isDefault;
            property.CurrentValue = isDefault;
            property.IsModified = false;
        }
    }

    /// <summary>
    /// Uploads processed bytes and adds the backing <see cref="Models.File"/> row. The row is
    /// added but NOT saved: the caller saves it inside the same transaction as the image row.
    /// </summary>
    private async Task<Models.File> UploadAndRecordAsync(
        byte[] bytes, string extension, long userId, List<string> uploadedBlobNames, CancellationToken ct)
    {
        var blobName = $"{Guid.NewGuid()}{extension}";
        using var stream = new MemoryStream(bytes);
        await blobStorage.UploadAsync(BlobContainers.FilamentImages, blobName, stream);

        // Recorded only after the upload succeeds, so the compensating delete never targets
        // a blob that was never written.
        uploadedBlobNames.Add(blobName);

        var file = new Models.File
        {
            Path = blobName,
            Size = bytes.LongLength,
            CreatedById = userId,
            UpdatedById = userId
        };
        context.Files.Add(file);
        return file;
    }
}
