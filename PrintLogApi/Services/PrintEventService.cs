using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Services.PlanLimits;
using PrintLogApi.Workspaces;
using static PrintLogApi.Models.Print;

namespace PrintLogApi.Services;

public class PrintEventService(
    PrintLogContext context,
    IPrintService printService,
    IPrintFinishNotifier printFinishNotifier,
    IPrintStartNotifier printStartNotifier,
    IBlobStorageService blobStorageService,
    IImageProcessingService imageProcessing,
    IProcessedImageWriter imageWriter,
    ICacheVersionService cacheVersionService,
    TimeProvider clock,
    IPlanLimits planLimits,
    IWorkspaceCallers workspaceCallers,
    IWorkspaceAccess workspaceAccess,
    ILogger<PrintEventService> logger) : IPrintEventService
{
    private const string printImageContainerName = BlobContainers.PrintImages;

    /// <summary>
    /// How recently a print must have been created for <see cref="HasPrintToFinish"/> to count it
    /// (#295). The check lets a notifier or webhook finish through a live bridge so a print it
    /// started before the bridge went live is closed. A print open longer than this is not that
    /// job: it is one whose finish was lost (production has some from before #292 and #295), and
    /// letting a later job of the same file close it would charge the spool for a job the bridge
    /// already logs and charges. 72 hours covers a print started just before a mid-print bridge
    /// install; prints rarely run longer. Nothing records when a bridge went live (a stale bridge
    /// coming back is just a heartbeat), so creation time is the anchor. <see cref="Finished"/>
    /// itself has no bound: without a live bridge a finish closes what it always did.
    /// </summary>
    public static readonly TimeSpan FinishForBridgeWithin = TimeSpan.FromHours(72);

    public async Task<PrintStartedResult> Started(PrintStartedEvent started)
    {
        if (await FindByExternalId(started) is { } existing)
        {
            // A redelivered start. The first delivery already created the print and attached its
            // snapshot; doing either again is the duplicate this pipeline exists to prevent.
            return new PrintStartedResult(existing, WasReplayed: true);
        }

        var printer = await context.Printers
            .Where(p => p.Id == started.PrinterId)
            .Include(p => p.LoadedFilaments!)
                .ThenInclude(pf => pf.Filament)
            .FirstOrDefaultAsync();

        // A printer id that names no printer: deleted, or mistyped in the user's moonraker.conf.
        // It was a NullReferenceException and a 500; the Moonraker notifier routes map this
        // to a 404 (#309). OctoPrint's webhook does not catch it yet, so there it is still a 500.
        if (printer is null)
        {
            throw new PrinterDoesNotExistException($"No printer with id {started.PrinterId} exists.");
        }

        // The printer must be in a workspace where the user can log prints, and in the reporting
        // credential's own workspace when it is bound to one (spec section 6.7).
        var roles = await workspaceCallers.ForUserAsync(started.UserId, null, CancellationToken.None);
        if ((started.WorkspaceId is { } bound && printer.WorkspaceId != bound)
            || !workspaceAccess.Can(roles, printer.WorkspaceId, WorkspaceAction.CreatePrint))
        {
            throw new UserCannotAccessPrinterException();
        }

        var print = new Print
        {
            Status = PrintStatus.Printing,
            Source = started.Source,
            CreatedById = started.UserId,
            UpdatedById = started.UserId,
            Printer = printer,
            Title = started.Title,
            FileName = started.FileName,
            FileHash = started.FileHash,
            StartDate = started.StartDate,
            EstimatedPrintTimeInSeconds = started.EstimatedPrintTimeInSeconds,
            ExternalSource = started.ExternalSource,
            ExternalId = started.ExternalId,
            AllowComments = await DefaultAllowComments(started.UserId),
            ViewStatus = await DefaultViewStatus(started.UserId),
            FilamentUsage = new List<PrintFilament>(),
        };

        var loaded = printer.LoadedFilaments ?? new List<PrinterFilament>();
        foreach (var usage in started.Usage)
        {
            print.FilamentUsage.Add(new PrintFilament
            {
                EstimatedSource = usage.EstimatedSource,
                Id = Guid.Empty,
                FilamentId = SpoolInSlot(loaded, usage.Slot),
                Slot = usage.Slot,
                EstimatedLengthInM = usage.EstimatedLengthInM,
                Source = usage.Source,
                LengthInM = usage.LengthInM,
                Notes = usage.Notes,
            });
        }
        if (print.FilamentUsage.Count > 0)
        {
            await printService.UpdateFilamentUsageWeights(print);
        }

        context.Prints.Add(print);

        StoredSnapshot? snapshot = null;
        if (started.Snapshot is not null && PlanLimitValues.For(await planLimits.ForResourceAsync(printer.WorkspaceId, printer.UserId, CancellationToken.None)).MaxImages > 0)
        {
            // A new print has no images yet, so this one is first and the default.
            snapshot = await AddSnapshot(print, started.Snapshot, started.UserId, displayOrder: 0);
        }

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A racing delivery of the same start won IX_Prints_User_ExternalSource_ExternalId.
            context.ChangeTracker.Clear();
            if (snapshot is not null)
            {
                await DeleteOrphanedSnapshot(snapshot);
            }
            if (await FindByExternalId(started) is { } winner)
            {
                return new PrintStartedResult(winner, WasReplayed: true);
            }
            throw;
        }

        // Saving straight through the context skips the invalidation the controllers do, so the
        // cached print summary and analytics would keep serving pre-print figures.
        cacheVersionService.InvalidateResourceCaches(started.UserId, printer.WorkspaceId);
        printStartNotifier.NotifyIfJustStarted(print, previousStatus: null);
        return new PrintStartedResult(print, WasReplayed: false);
    }

    public Task<Print?> Finished(PrintFinishedEvent finished) => Finished(finished, retryIfRaced: true);

    private Task<long?> PrinterWorkspaceAsync(long printerId) =>
        context.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).FirstOrDefaultAsync();

    public async Task<bool> HasPrintToFinish(PrintFinishedEvent finished)
    {
        if (MatchingPrints(finished) is not { } query)
        {
            return false;
        }

        // CreatedDate, not StartDate: SQLite cannot compare a DateTimeOffset.
        var createdSince = clock.GetUtcNow().UtcDateTime - FinishForBridgeWithin;
        return await query.AnyAsync(p => p.CreatedDate > createdSince);
    }

    /// <summary>
    /// The Printing prints <paramref name="finished"/> could close, or null when it carries
    /// nothing that correlates it with a start.
    /// </summary>
    private IQueryable<Print>? MatchingPrints(PrintFinishedEvent finished)
    {
        var query = context.Prints
            .Where(p => p.CreatedById == finished.UserId && p.Status == PrintStatus.Printing);

        if (finished.FileHash is { } hash)
        {
            query = query.Where(p => p.FileHash == hash);
        }
        else if (finished.FileName is { } fileName)
        {
            query = query.Where(p => p.FileName == fileName);
        }
        else
        {
            return null;
        }

        if (finished.PrinterId is { } printerId)
        {
            query = query.Where(p => p.PrinterId == printerId);
        }

        if (finished.ExternalSource is { } externalSource)
        {
            query = query.Where(p => p.ExternalSource == externalSource);
        }

        return query;
    }

    private async Task<Print?> Finished(PrintFinishedEvent finished, bool retryIfRaced)
    {
        if (MatchingPrints(finished) is not { } query)
        {
            // Nothing else correlates a finish with its start.
            logger.LogWarning("Not enough information in the print event to find the matching print.");
            return null;
        }

        var print = await query
            .OrderByDescending(p => p.CreatedDate)
            .Include(p => p.FilamentUsage!)
                .ThenInclude(pf => pf.Filament)
            .Include(p => p.Printer)
                .ThenInclude(pr => pr.LoadedFilaments!)
                    .ThenInclude(pf => pf.Filament)
            .FirstOrDefaultAsync();

        if (print is null)
        {
            logger.LogWarning("Matching print was not found.");
            return null;
        }

        print.Status = finished.Status;
        print.PrintTimeInSeconds = finished.PrintTimeInSeconds;
        print.UpdatedById = finished.UserId;
        context.Entry(print).State = EntityState.Modified;

        // A row a start linked to a spool the print may not use, before SpoolInSlot checked. The
        // finish below writes its length, so it keeps the measurement but loses the spool. Another
        // member's spool in the printer's workspace stays, and so does the creator's own spool
        // whose workspace is not filled in yet.
        foreach (var row in print.FilamentUsage!.Where(r => r.Filament != null
            && r.Filament.CreatedById != print.CreatedById
            && (r.Filament.WorkspaceId is null || r.Filament.WorkspaceId != print.Printer.WorkspaceId)))
        {
            row.FilamentId = null;
            row.Filament = null;
        }

        // Moonraker's per-spool reports (#171), when the notifier collected any, are the better
        // account of the job than its single total, which cannot say which spool it came from.
        var accumulated = await context.SpoolmanUsages.Where(u => u.PrintId == print.Id).ToListAsync();
        var replaced = accumulated.Count > 0 && await ReplaceUsageWithAccumulations(print, accumulated, finished.UserId);
        context.SpoolmanUsages.RemoveRange(accumulated);

        if (replaced)
        {
            await printService.UpdateFilamentUsageWeights(print);
        }
        else if (finished.ActualLengthInM is { } lengthInM)
        {
            if (print.FilamentUsage!.Count > 0)
            {
                var first = print.FilamentUsage.ElementAt(0);
                first.LengthInM = lengthInM;
                first.Source = PrintFilament.SourceMeasurement.Length;
            }
            else
            {
                var loaded = print.Printer.LoadedFilaments ?? new List<PrinterFilament>();
                print.FilamentUsage.Add(new PrintFilament
                {
                    EstimatedSource = PrintFilament.SourceMeasurement.Length,
                    Id = Guid.Empty,
                    FilamentId = SpoolInSlot(loaded, 0),
                    EstimatedLengthInM = lengthInM,
                    Source = PrintFilament.SourceMeasurement.Length,
                    LengthInM = lengthInM,
                    Notes = "",
                });
            }

            await printService.UpdateFilamentUsageWeights(print);
        }

        StoredSnapshot? snapshot = null;
        if (finished.Snapshot is not null)
        {
            var maxImages = PlanLimitValues.For(await planLimits.ForResourceAsync(print.Printer.WorkspaceId, print.Printer.UserId, CancellationToken.None)).MaxImages;
            var existingImageCount = await context.PrintImages.CountAsync(pi => pi.PrintId == print.Id);
            if (existingImageCount < maxImages)
            {
                // The print may already have an image from its start.
                var maxDisplayOrder = await context.PrintImages
                    .Where(pi => pi.PrintId == print.Id)
                    .MaxAsync(pi => (int?)pi.DisplayOrder) ?? -1;
                snapshot = await AddSnapshot(print, finished.Snapshot, finished.UserId, maxDisplayOrder + 1);
                if (snapshot is not null)
                {
                    var fileId = snapshot.FileId;

                    // The newest snapshot becomes the default.
                    var otherDefaults = await context.PrintImages
                        .Where(p => p.PrintId == print.Id && p.IsDefault == true && p.FileId != fileId)
                        .ToListAsync();
                    otherDefaults.ForEach(p => p.IsDefault = false);
                }
            }
        }

        if (!await PrintFinishTransition.SaveIfStillUnfinished(context, print, finished.UserId))
        {
            // An overlapping delivery finished this print first (#199). Run again against what it
            // stored, exactly as a later redelivery would: the print no longer matches, so this
            // one changes nothing and does not notify a second time.
            context.ChangeTracker.Clear();
            // A loss can also be this request's own commit seen through a retried save (see
            // PrintFinishTransition), so the cache may be stale either way. Invalidating is cheap.
            cacheVersionService.InvalidateResourceCaches(finished.UserId, await PrinterWorkspaceAsync(print.PrinterId));
            if (snapshot is not null)
            {
                await DeleteOrphanedSnapshot(snapshot);
            }
            if (retryIfRaced)
            {
                return await Finished(finished, retryIfRaced: false);
            }
            logger.LogWarning("The matching print was finished by another request.");
            return null;
        }
        cacheVersionService.InvalidateResourceCaches(finished.UserId, await PrinterWorkspaceAsync(print.PrinterId));

        // Only a Printing print matches above, and the save claimed its move out of Printing, so
        // this is the transition to finished and no other request notifies it.
        await printFinishNotifier.NotifyIfJustFinished(print, PrintStatus.Printing);

        return print;
    }

    public async Task<bool> DropNotifierEventForBridge(long userId, long printerId, string kind)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        // One statement, so concurrent events cannot lose an increment.
        var dropped = await LiveBridges(userId, printerId, kind, now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.DroppedNotifierEventCount, c => c.DroppedNotifierEventCount + 1)
                .SetProperty(c => c.LastDroppedNotifierEventAt, now));

        return dropped > 0;
    }

    public Task<OpenNotifierPrint?> FindOpenNotifierPrint(long userId, long printerId, CancellationToken ct)
    {
        var bridges = LiveBridges(userId, printerId, Connection.MoonrakerKind, clock.GetUtcNow().UtcDateTime);

        // Newest by Id: StartDate is a DateTimeOffset, which SQLite cannot order by.
        return context.Prints
            .Where(p => p.PrinterId == printerId
                && p.CreatedById == userId
                && p.Status == PrintStatus.Printing
                && p.ExternalSource == Controllers.MoonrakerController.NotifierSource)
            .OrderByDescending(p => p.Id)
            .Select(p => new OpenNotifierPrint(p.Id, bridges.Any()))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The printer's bridge connections of <paramref name="kind"/> seen within
    /// <see cref="Connection.StaleAfter"/> of <paramref name="now"/>. A stale bridge does not count:
    /// while it is down, the notifier or webhook is the only thing logging the printer.
    /// <para>
    /// One kind, not every <see cref="Connection.BridgeKinds"/> entry (printlog-bridge#82): a
    /// Moonraker notifier event is dropped only for a <c>moonraker</c> bridge (#150), an OctoPrint
    /// webhook event only for an <c>octoprint</c> one (#291). The drop count drives the notice on
    /// the connection that tells the user to remove the integration the bridge duplicates, which
    /// only means something on a connection of that kind. Spoolman <c>/use</c> stays Moonraker-only
    /// to agree with the notifier drop: it lands only on a notifier print, which exists only when
    /// the notifier's start was not dropped. A notifier print started before its bridge went live
    /// is still closed by its own finish (#295), but <c>/use</c> stops recording on it once the
    /// bridge is live, so the bridge never shares a spool report with it. The config block
    /// already leaves the notifier out for a printer with a bridge of any kind.
    /// </para>
    /// </summary>
    private IQueryable<Connection> LiveBridges(long userId, long printerId, string kind, DateTime now)
    {
        var liveSince = now - Connection.StaleAfter;
        return context.Connections
            .Where(c => c.UserId == userId
                && c.PrinterId == printerId
                && c.Kind == kind
                && c.LastSeenAt > liveSince);
    }

    /// <summary>
    /// Replaces the print's usage rows with one per accumulated spool, charging each what Moonraker
    /// reported for it. A spool deleted since (filaments are hard-deleted) is skipped.
    /// </summary>
    /// <returns>False, leaving the print's usage as it was, when no accumulated spool still exists.</returns>
    private async Task<bool> ReplaceUsageWithAccumulations(Print print, List<SpoolmanUsage> accumulated, long userId)
    {
        var ids = accumulated.Select(u => u.FilamentId).ToList();
        // Spools in the print's workspace (its printer's); any other is not the user's to charge.
        var workspaceId = await PrinterWorkspaceAsync(print.PrinterId);
        var existing = (await context.Filaments
            .Where(f => ids.Contains(f.Id) && f.WorkspaceId != null && f.WorkspaceId == workspaceId)
            .Select(f => f.Id)
            .ToListAsync()).ToHashSet();
        var kept = accumulated.Where(u => existing.Contains(u.FilamentId)).OrderBy(u => u.UpdatedAt).ToList();
        if (kept.Count == 0)
        {
            return false;
        }

        // One spool keeps the slot and estimate the started event gave its usage, but a slot only on
        // a single-tool printer (the started row's 0 says nothing about where a multi-slot spool sits).
        // Several spools cannot share either. The actual length is never copied into the estimate:
        // that would put a perfect sample into the accuracy analytics.
        var started = kept.Count == 1 ? print.FilamentUsage!.FirstOrDefault() : null;
        var slot = print.Printer.SlotCount > 1 ? null : started?.Slot;

        context.PrintFilament.RemoveRange(print.FilamentUsage!);
        print.FilamentUsage!.Clear();
        foreach (var usage in kept)
        {
            // A spool Moonraker took back more from than it gave records nothing, never a negative length.
            var lengthInM = Math.Round(Math.Max(0, usage.LengthMm) / 1000, 3);
            print.FilamentUsage.Add(new PrintFilament
            {
                EstimatedSource = started?.EstimatedSource ?? PrintFilament.SourceMeasurement.Length,
                Id = Guid.Empty,
                FilamentId = usage.FilamentId,
                Slot = slot,
                EstimatedAmountMg = started?.EstimatedAmountMg,
                EstimatedLengthInM = started?.EstimatedLengthInM,
                EstimatedVolumeMl = started?.EstimatedVolumeMl,
                Source = PrintFilament.SourceMeasurement.Length,
                LengthInM = lengthInM,
                Notes = "Reported by Moonraker's Spoolman integration",
            });
        }
        return true;
    }

    /// <summary>
    /// The spool loaded in <paramref name="slot"/>. Slot 0 falls back to a spool loaded with no
    /// slot, which is how every single-tool printer was loaded before slots existed. A row naming
    /// a spool the printer's owner does not own is skipped (<see cref="SpoolOwnership.LoadedRowCounts"/>),
    /// so the print's row records its usage with no spool, as for an empty slot. The rows need
    /// their Filament loaded.
    /// </summary>
    private static Guid? SpoolInSlot(IEnumerable<PrinterFilament> loaded, int slot)
    {
        var rows = loaded.Where(SpoolOwnership.Counts).ToList();
        var inSlot = rows.FirstOrDefault(pf => pf.Slot == slot);
        if (inSlot is null && slot == 0)
        {
            inSlot = rows.Where(pf => pf.Slot is null).OrderBy(pf => pf.LoadedDateTime).FirstOrDefault();
        }
        return inSlot?.FilamentId;
    }

    private async Task<Print?> FindByExternalId(PrintStartedEvent started)
    {
        var printId = await context.Prints
            .Where(p => p.CreatedById == started.UserId
                && p.ExternalSource == started.ExternalSource
                && p.ExternalId == started.ExternalId)
            .Select(p => (long?)p.Id)
            .FirstOrDefaultAsync();
        return printId is { } id ? await printService.GetPrintById(id) : null;
    }

    /// <summary>The original's File id and every blob name one snapshot was uploaded under.</summary>
    private sealed record StoredSnapshot(Guid FileId, IReadOnlyList<string> BlobNames);

    /// <summary>
    /// Processes <paramref name="image"/> like any print image upload (decoded, re-encoded,
    /// thumbnail) and attaches it as the print's default image. Returns null, attaching nothing,
    /// when the snapshot is not a supported image: a bad camera frame must not fail the event.
    /// </summary>
    private async Task<StoredSnapshot?> AddSnapshot(Print print, IFormFile image, long userId, int displayOrder)
    {
        ProcessedImage processed;
        try
        {
            await using var uploadFileStream = image.OpenReadStream();
            processed = await imageProcessing.ProcessAsync(uploadFileStream, ImageProcessingOptions.PrintUploads);
        }
        catch (InvalidImageException ex)
        {
            logger.LogWarning("Skipped a snapshot that is not a supported image: {Reason}", ex.Message);
            return null;
        }

        var uploadedBlobNames = new List<string>();
        StoredImageFiles files;
        try
        {
            files = await imageWriter.WriteAsync(printImageContainerName, processed, userId, uploadedBlobNames);
        }
        catch
        {
            await imageWriter.DeleteBlobsQuietlyAsync(printImageContainerName, uploadedBlobNames);
            throw;
        }

        var snapshot = new PrintImage
        {
            CreatedById = userId,
            UpdatedById = userId,
            Print = print,
            IsDefault = true,
            DisplayOrder = displayOrder,
        };
        files.ApplyTo(snapshot, processed);
        context.PrintImages.Add(snapshot);
        return new StoredSnapshot(files.Original.Id, uploadedBlobNames);
    }

    /// <summary>
    /// Deletes the blobs of a snapshot whose save lost a race, unless its file row was stored
    /// after all: a commit whose retried save reported a loss did store it, and the image is
    /// then live. The original and its thumbnail are saved together, so the original's row
    /// answers for both. Best effort: a blob left behind costs storage, not correctness, so a
    /// failed delete is logged and does not fail the event.
    /// </summary>
    private async Task DeleteOrphanedSnapshot(StoredSnapshot snapshot)
    {
        try
        {
            if (await context.Files.AnyAsync(f => f.Id == snapshot.FileId))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check whether snapshot {FileId} was stored.", snapshot.FileId);
            return;
        }

        foreach (var blobName in snapshot.BlobNames)
        {
            try
            {
                await blobStorageService.DeleteBlobAsync(printImageContainerName, blobName);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete the unreferenced snapshot {BlobName}.", blobName);
            }
        }
    }

    /// <summary>The user's last choice of whether comments are allowed, or false.</summary>
    private async Task<bool> DefaultAllowComments(long userId)
    {
        const int lastSelectedAllowCommentsUserSettingTypeId = 3;
        var value = await context.UserSettings
            .Where(u => u.UserId == userId && u.UserSettingTypeId == lastSelectedAllowCommentsUserSettingTypeId)
            .Select(u => u.Value)
            .FirstOrDefaultAsync();
        return bool.TryParse(value, out var allowComments) && allowComments;
    }

    /// <summary>The user's default view status, or Private.</summary>
    private async Task<PrintViewStatus> DefaultViewStatus(long userId)
    {
        const int defaultViewStatusUserSettingTypeId = 1;
        var value = await context.UserSettings
            .Where(u => u.UserId == userId && u.UserSettingTypeId == defaultViewStatusUserSettingTypeId)
            .Select(u => u.Value)
            .FirstOrDefaultAsync();
        return Enum.TryParse(value, out PrintViewStatus viewStatus) ? viewStatus : PrintViewStatus.Private;
    }
}
