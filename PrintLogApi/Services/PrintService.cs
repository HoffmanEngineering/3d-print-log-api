using System.Globalization;
using System.Linq.Expressions;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using CsvHelper;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Achievements;
using PrintLogApi.Exceptions;
using PrintLogApi.Extensions;
using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Models.SortEnums;
using PrintLogApi.Profiles;
using PrintLogApi.Workspaces;
using static PrintLogApi.Models.Print;
using static PrintLogApi.Services.MeasurementUtilities;

namespace PrintLogApi.Services;

public sealed class PrintService(
    PrintLogContext context,
    IMapper mapper,
    TelemetryClient telemetry,
    IFilamentService filamentService,
    IPrinterService printerService,
    INotificationService notificationService,
    ICacheVersionService cacheVersionService,
    IPrintFinishNotifier printFinishNotifier,
    IPrintStartNotifier printStartNotifier,
    IWorkspaceCallers workspaceCallers,
    IWorkspaceAccess workspaceAccess) : IPrintService
{
    /// <summary>
    /// The user's roles in every workspace they belong to. A role check reads only these, never
    /// the active workspace, so this answers it the same as the request's own caller would.
    /// </summary>
    private Task<WorkspaceCaller> RolesAsync(long userId, CancellationToken ct = default) =>
        workspaceCallers.ForUserAsync(userId, null, ct);

    /// <summary>
    /// Whether the user may edit or delete the print: its creator with EditOwnPrint in its
    /// printer's workspace, anyone with EditAnyPrint there (spec section 5).
    /// </summary>
    private bool CanEditPrint(WorkspaceCaller caller, long? workspaceId, long createdById) =>
        workspaceAccess.CanEdit(caller, workspaceId, createdById, WorkspaceAction.EditOwnPrint, WorkspaceAction.EditAnyPrint);

    private Task<long?> PrinterWorkspaceAsync(long printerId, CancellationToken ct = default) =>
        context.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Whether a print on <paramref name="printerId"/> may belong to <paramref name="projectId"/>:
    /// the project must be in the printer's workspace and <paramref name="userId"/> a member
    /// there (spec section 4). A printer with no workspace fits no project.
    /// </summary>
    private Task<bool> ProjectFitsPrinterAsync(long userId, Guid projectId, long printerId, CancellationToken ct = default) =>
        context.Projects.AnyAsync(p => p.Id == projectId
            && p.WorkspaceId != null
            && context.Printers.Any(pr => pr.Id == printerId && pr.WorkspaceId == p.WorkspaceId)
            && context.Memberships.Any(m => m.WorkspaceId == p.WorkspaceId && m.UserId == userId), ct);

    /// <summary>
    /// Whether <paramref name="userId"/> may link these spools to a print on
    /// <paramref name="printerId"/>: each must be in the printer's workspace and their role there
    /// must allow using spools (spec section 4).
    /// </summary>
    private async Task<bool> CanUseSpoolsOnPrinterAsync(long userId, long printerId, IEnumerable<Guid> filamentIds, CancellationToken ct = default)
    {
        var ids = filamentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return true;
        }

        var workspaceId = await PrinterWorkspaceAsync(printerId, ct);
        return await filamentService.CanUseAllFilaments(await RolesAsync(userId, ct), workspaceId, ids);
    }

    /// <summary>Maximum length of the free-text search term.</summary>
    public const int MaxSearchQueryLength = 200;

    /// <summary>Most ids a single bulk request may carry.</summary>
    private const int MaxBulkPrintIds = 200;

    /// <summary>The only fields a bulk update may reset to null.</summary>
    private static readonly HashSet<string> ClearableBulkFields = new(StringComparer.Ordinal) { "projectId" };

    /// <remarks>
    /// Two races are known and deliberately unhandled, both for the same reason: the write
    /// is one transaction, so either outcome is "nothing happened", and the operation is
    /// idempotent, so a retry gets the right answer. A project or printer deleted between
    /// phase one and the save fails the foreign key rather than returning the phase-one 400;
    /// a print deleted in the same window fails the save. Neither leaves a partial write,
    /// and adding row versions here would make this one endpoint pair unlike every other
    /// write in the API, which is last-write-wins throughout.
    /// </remarks>
    public async Task<BulkPrintOperationResult> BulkUpdatePrints(long userId, BulkUpdatePrintsDto dto, CancellationToken ct)
    {
        // ---- Phase one: validate the shared inputs. A bad project id is one clean 400,
        // not 200 prints' worth of identical per-item failures. ----
        var printIds = dto.PrintIds ?? [];
        if (printIds.Count == 0)
        {
            throw new BulkRequestInvalidException("printIds must contain at least one id.");
        }
        if (printIds.Count > MaxBulkPrintIds)
        {
            throw new BulkRequestInvalidException($"printIds must contain at most {MaxBulkPrintIds} ids.");
        }
        if (printIds.Count != printIds.Distinct().Count())
        {
            throw new BulkRequestInvalidException("printIds must not contain duplicates.");
        }

        var clear = new HashSet<string>(dto.Clear ?? [], StringComparer.Ordinal);
        foreach (var field in clear)
        {
            if (!ClearableBulkFields.Contains(field))
            {
                throw new BulkRequestInvalidException($"'{field}' is not a clearable field.");
            }
        }

        var hasUpdate = dto.Status.HasValue || dto.ProjectId.HasValue || dto.ViewStatus.HasValue
            || dto.PrinterId.HasValue || dto.AllowComments.HasValue || dto.AllowFileDownloads.HasValue;
        if (!hasUpdate && clear.Count == 0)
        {
            throw new BulkRequestInvalidException("At least one field must be set or cleared.");
        }

        if (dto.ProjectId.HasValue && clear.Contains("projectId"))
        {
            throw new BulkRequestInvalidException("'projectId' cannot be both set and cleared.");
        }

        if (dto.Status.HasValue && !Enum.IsDefined(dto.Status.Value))
        {
            throw new BulkRequestInvalidException("status is not a defined value.");
        }
        if (dto.ViewStatus.HasValue && !Enum.IsDefined(dto.ViewStatus.Value))
        {
            throw new BulkRequestInvalidException("viewStatus is not a defined value.");
        }

        // A project outside every workspace the caller belongs to does not exist for them. One in
        // a workspace they do belong to is checked per print below, against that print's printer.
        long? targetProjectWorkspaceId = null;
        if (dto.ProjectId.HasValue)
        {
            targetProjectWorkspaceId = await context.Projects
                .Where(p => p.Id == dto.ProjectId.Value
                    && p.WorkspaceId != null
                    && context.Memberships.Any(m => m.WorkspaceId == p.WorkspaceId && m.UserId == userId))
                .Select(p => p.WorkspaceId)
                .FirstOrDefaultAsync(ct);
            if (targetProjectWorkspaceId == null)
            {
                throw new BulkRequestInvalidException("Project not found.");
            }
        }
        var roles = await RolesAsync(userId, ct);
        if (dto.PrinterId.HasValue &&
            !await context.Printers.InWorkspaces(roles.WorkspaceIds).AnyAsync(p => p.Id == dto.PrinterId.Value, ct))
        {
            throw new BulkRequestInvalidException("Printer not found.");
        }

        // ---- Phase two: resolve each id, then write once. ----
        // Printer is included because the authorization rule reads its workspace.
        var prints = await context.Prints
            .Include(p => p.Printer)
            .Where(p => printIds.Contains(p.Id))
            .ToListAsync(ct);

        var byId = prints.ToDictionary(p => p.Id);

        // A print's project must stay in its printer's workspace. When the request moves prints
        // to another printer or into a project, each print's resulting pair is checked.
        long? targetPrinterWorkspaceId = dto.PrinterId.HasValue
            ? await context.Printers.Where(p => p.Id == dto.PrinterId.Value).Select(p => p.WorkspaceId).FirstOrDefaultAsync(ct)
            : null;
        var keptProjectIds = dto.PrinterId.HasValue && !dto.ProjectId.HasValue && !clear.Contains("projectId")
            ? prints.Where(p => p.ProjectId != null).Select(p => p.ProjectId!.Value).Distinct().ToList()
            : [];
        var keptProjectWorkspaces = keptProjectIds.Count == 0
            ? new Dictionary<Guid, long?>()
            : await context.Projects.Where(p => keptProjectIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.WorkspaceId, ct);

        var result = new BulkPrintResultDto();
        var affectedUserIds = new HashSet<long> { userId };
        var affectedWorkspaceIds = new HashSet<long>();

        foreach (var printId in printIds)
        {
            if (!byId.TryGetValue(printId, out var print))
            {
                result.Failed.Add(new BulkPrintFailureDto { Id = printId, Reason = "NotFound" });
                continue;
            }

            // Parity with PutPrint and UpdatePrintStatus: EditOwnPrint on one's own print,
            // EditAnyPrint on any, in the print's workspace. A print never moves to a printer in
            // another workspace.
            if (!CanEditPrint(roles, print.Printer.WorkspaceId, print.CreatedById)
                || (dto.PrinterId.HasValue && targetPrinterWorkspaceId != print.Printer.WorkspaceId))
            {
                result.Failed.Add(new BulkPrintFailureDto { Id = printId, Reason = "Forbidden" });
                continue;
            }

            if (dto.ProjectId.HasValue || dto.PrinterId.HasValue)
            {
                var printerWorkspaceId = dto.PrinterId.HasValue ? targetPrinterWorkspaceId : print.Printer.WorkspaceId;
                var projectWorkspaceId = dto.ProjectId.HasValue ? targetProjectWorkspaceId
                    : clear.Contains("projectId") || print.ProjectId == null ? null
                    : keptProjectWorkspaces.GetValueOrDefault(print.ProjectId.Value);
                var hasProject = dto.ProjectId.HasValue || (!clear.Contains("projectId") && print.ProjectId != null);
                if (hasProject && (projectWorkspaceId == null || projectWorkspaceId != printerWorkspaceId))
                {
                    result.Failed.Add(new BulkPrintFailureDto { Id = printId, Reason = "Forbidden" });
                    continue;
                }
            }

            if (dto.Status.HasValue) print.Status = dto.Status.Value;
            if (dto.ViewStatus.HasValue) print.ViewStatus = dto.ViewStatus.Value;
            if (dto.PrinterId.HasValue) print.PrinterId = dto.PrinterId.Value;
            if (dto.AllowComments.HasValue) print.AllowComments = dto.AllowComments.Value;
            if (dto.AllowFileDownloads.HasValue) print.AllowFileDownloads = dto.AllowFileDownloads.Value;
            if (dto.ProjectId.HasValue) print.ProjectId = dto.ProjectId.Value;
            if (clear.Contains("projectId")) print.ProjectId = null;

            // UpdateTimestamps sets UpdatedDate but never UpdatedById, so without this the
            // row would claim it changed just now while still naming the previous editor.
            // UpdatePrintStatus assigns it for the same reason.
            print.UpdatedById = userId;

            // The print's creator, the printer's owner and every member of the workspace read
            // cached summaries containing it.
            affectedUserIds.Add(print.CreatedById);
            affectedUserIds.Add(print.Printer.UserId);
            if (print.Printer.WorkspaceId is { } workspaceId)
            {
                affectedWorkspaceIds.Add(workspaceId);
            }

            result.Succeeded.Add(printId);
        }

        if (result.Succeeded.Count > 0)
        {
            await context.SaveChangesAsync(ct);
        }

        return new BulkPrintOperationResult(result, affectedUserIds, [], affectedWorkspaceIds);
    }

    public async Task<McpPage<PrintListItem>> SearchOwnPrintsForMcp(
        WorkspaceCaller caller, int page, int pageSize, PrintStatus? status, long? printerId,
        Guid? filamentId, DateTimeOffset? from, DateTimeOffset? to, string? searchQuery,
        CancellationToken ct)
    {
        var workspaceIds = caller.WorkspaceIds;
        var query = context.Prints.AsNoTracking().InWorkspace(caller.ActiveWorkspaceId);

        if (searchQuery is not null && string.IsNullOrWhiteSpace(searchQuery))
        {
            throw McpToolException.InvalidArguments("query must not be empty.");
        }
        if (searchQuery is { Length: > MaxSearchQueryLength })
        {
            throw McpToolException.InvalidArguments(
                $"query must be {MaxSearchQueryLength} characters or fewer.");
        }
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            // Substring, not word-boundary: users type partial names, so "bench" must find
            // "Dual Color 3D Benchy". Searching the project name too means a user who
            // remembers the project rather than the print can still find it.
            var term = searchQuery.Trim().ToLower();
            query = query.Where(p =>
                p.Title!.ToLower().Contains(term)
                // Membership, not merely non-null: matching on a project outside the caller's
                // workspaces would turn search_prints into an existence oracle for another
                // workspace's project names (guess a name, see whether a hit comes back).
                || (p.Project != null
                    && p.Project.WorkspaceId != null
                    && workspaceIds.Contains(p.Project.WorkspaceId.Value)
                    && p.Project.Name!.ToLower().Contains(term)));
        }

        if (status.HasValue)
        {
            query = query.Where(p => p.Status == status.Value);
        }
        if (printerId.HasValue)
        {
            query = query.Where(p => p.PrinterId == printerId.Value);
        }
        if (filamentId.HasValue)
        {
            query = query.Where(p => p.FilamentUsage!.Any(f => f.FilamentId == filamentId.Value));
        }
        if (from.HasValue)
        {
            query = query.Where(p => p.StartDate >= from.Value);
        }
        if (to.HasValue)
        {
            query = query.Where(p => p.StartDate <= to.Value);
        }

        var totalCount = await query.CountAsync(ct);

        var rows = await query
            .OrderByDescending(p => p.StartDate).ThenByDescending(p => p.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(ExpressionSplice.With((Print p, long materialMg, bool materialIsEstimated) => new
            {
                p.Id,
                p.Title,
                p.Status,
                // Gate related names on membership, not merely on non-null. A corrupt or imported
                // row can point at a project in a workspace the caller is not in, and its NAME is
                // that workspace's data. The printer is in the active workspace by the filter.
                PrinterId = p.Printer != null ? (long?)p.PrinterId : null,
                PrinterName = p.Printer != null ? p.Printer.Name : null,
                p.StartDate,
                // Canonical material usage: the per-filament rows, each resolved by
                // FilamentProfile.UsageRowMg (PrintMetrics.RowsMgExpr). The scalar
                // Print.FilamentUsageMg is legacy and not maintained, so it must not be used.
                // Mirrors PrintProfile / remaining-weight.
                MaterialMg = materialMg,
                p.PrintTimeInSeconds,
                p.EstimatedPrintTimeInSeconds,
                // Material provenance: true when ANY contributing usage row fell back to its estimate.
                MaterialIsEstimated = materialIsEstimated,
                ProjectId = p.Project != null && p.Project.WorkspaceId != null && workspaceIds.Contains(p.Project.WorkspaceId.Value) ? p.ProjectId : null,
                ProjectName = p.Project != null && p.Project.WorkspaceId != null && workspaceIds.Contains(p.Project.WorkspaceId.Value) ? p.Project.Name : null,
            }, PrintMetrics.RowsMgExpr, PrintMetrics.RowsAreEstimatedExpr))
            .ToListAsync(ct);

        var items = rows.Select(r =>
        {
            // In memory, so no EF constraint applies and the shared rule can be used directly.
            var seconds = PrintMetrics.Resolve(r.PrintTimeInSeconds, r.EstimatedPrintTimeInSeconds);
            return new PrintListItem(
                r.Id,
                r.Title!,
                r.Status.ToString(),
                r.PrinterId,
                r.PrinterName,
                r.StartDate,
                McpUnits.MgToGrams(r.MaterialMg),
                // Null, not 0, when nothing was recorded: a 0 would claim a measured zero.
                seconds > 0 ? seconds : (int?)null,
                PrintMetrics.IsEstimated(r.PrintTimeInSeconds, r.EstimatedPrintTimeInSeconds),
                r.MaterialIsEstimated,
                r.ProjectId,
                r.ProjectName);
        }).ToList();

        var totalPages = pageSize > 0 ? (int)Math.Ceiling(totalCount / (double)pageSize) : 0;
        return new McpPage<PrintListItem>(items, page, pageSize, totalCount, totalPages);
    }

    /// <summary>
    /// Hard cap on the per-filament rows returned by get_print. Real prints are bounded by a
    /// printer's tool/AMS slots (single digits), so truncation signals bad data.
    /// </summary>
    public const int MaxMaterialsUsed = 100;

    public async Task<PrintDetailResult?> GetOwnPrintDetailForMcp(WorkspaceCaller caller, long printId, CancellationToken ct)
    {
        var workspaceIds = caller.WorkspaceIds;
        var row = await context.Prints.AsNoTracking()
            .InWorkspaces(workspaceIds)
            .Where(p => p.Id == printId)
            .SelectWith((p, usageRow) => new
            {
                p.Id,
                p.Title,
                p.Status,
                // Membership-gated for the same reason as the filament rows below: a project in
                // a workspace the caller is not in would leak that workspace's chosen names. The
                // printer is in one of the caller's workspaces by the filter.
                PrinterId = p.Printer != null ? (long?)p.PrinterId : null,
                PrinterName = p.Printer != null ? p.Printer.Name : null,
                p.StartDate,
                p.PrintTimeInSeconds,
                p.EstimatedPrintTimeInSeconds,
                p.FileName,
                p.Url,
                p.ViewStatus,
                p.AllowComments,
                p.AllowFileDownloads,
                p.Notes,
                ProjectId = p.Project != null && p.Project.WorkspaceId != null && workspaceIds.Contains(p.Project.WorkspaceId.Value) ? p.ProjectId : null,
                ProjectName = p.Project != null && p.Project.WorkspaceId != null && workspaceIds.Contains(p.Project.WorkspaceId.Value) ? p.Project.Name : null,

                // Optional navigation => EF emits a LEFT JOIN, so rows with a NULL FilamentId
                // are preserved. An inner join would silently drop them and the per-material
                // rows would no longer add up to the material total below.
                // Not capped in SQL: EF cannot translate Take() inside a nested collection
                // projection. That is acceptable here because this collection is bounded by one
                // print's filament rows (a printer's tool/AMS slots — single digits), not by how
                // much data the user has. MaxMaterialsUsed below is a safety net against bad
                // data, not a paging mechanism.
                Usage = p.FilamentUsage!
                    .OrderBy(pf => pf.Id)
                    .Select(usageRow)
                    .ToList(),
            }, McpUsageRow.For(workspaceIds))
            .FirstOrDefaultAsync(ct);

        if (row is null)
        {
            return null;
        }

        var truncated = row.Usage.Count > MaxMaterialsUsed;

        var materialsUsed = row.Usage
            .Take(MaxMaterialsUsed)
            .Select(u => new MaterialUsage(
                u.Readable ? u.FilamentId : null,
                u.Readable ? u.Name : null,
                u.Readable ? u.Brand : null,
                u.Readable ? u.Material : null,
                u.Readable ? u.Color : null,
                McpUnits.MgToGrams(PrintMetrics.Round(u.Mg)),
                u.IsEstimated,
                // Unset (null) rather than 0 when that side recorded nothing usable, as before.
                u.ActualMg > 0 ? McpUnits.MgToGrams(PrintMetrics.Round(u.ActualMg)) : (double?)null,
                u.EstimatedMg > 0 ? McpUnits.MgToGrams(PrintMetrics.Round(u.EstimatedMg)) : (double?)null,
                u.Notes,
                u.Milliliters))
            .ToList();

        var seconds = PrintMetrics.Resolve(row.PrintTimeInSeconds, row.EstimatedPrintTimeInSeconds);

        // Over ALL rows, which are not capped in SQL, each rounded once the way
        // PrintMetrics.RowsMgExpr rounds in SQL, so the parts below sum to it and it matches
        // search_prints and the print list.
        var materialMg = row.Usage.Sum(u => PrintMetrics.Round(u.Mg));

        return new PrintDetailResult(
            row.Id, row.Title!, row.Status.ToString(), row.PrinterId, row.PrinterName,
            row.StartDate, McpUnits.MgToGrams(materialMg),
            // Null, not 0, when nothing was recorded: a 0 would claim a measured zero seconds.
            seconds > 0 ? seconds : (int?)null,
            PrintMetrics.IsEstimated(row.PrintTimeInSeconds, row.EstimatedPrintTimeInSeconds),
            // Over ALL usage rows, not just the ones that survived the MaxMaterialsUsed cap —
            // MaterialUsedGrams is computed over all of them too, so the flag must qualify the
            // same number.
            row.Usage.Any(u => u.IsEstimated),
            EstimatedCost: null, row.Notes, row.ProjectId, row.ProjectName,
            materialsUsed,
            truncated,
            materialsUsed.Sum(m => m.Grams),
            FileName: row.FileName, Url: row.Url, ViewStatus: row.ViewStatus.ToString(),
            EstimatedDurationSeconds: row.EstimatedPrintTimeInSeconds,
            AllowComments: row.AllowComments, AllowFileDownloads: row.AllowFileDownloads);
    }

    /// <summary>
    /// Returns a paged list of print summaries based on the search parameters.
    /// </summary>
    /// <param name="pagingRequest"></param>
    /// <param name="searchText"></param>
    /// <param name="sortRequest"></param>
    /// <param name="filterByPrinterIds"></param>
    /// <param name="filterByFilamentIds"></param>
    /// <param name="filterByStatus"></param>
    /// <param name="userId"></param>
    /// <param name="currentUserId"></param>
    /// <returns></returns>
    public async Task<PagedList<PrintSummaryDTO>> SearchPrintSummary(
        PagedRequest pagingRequest,
        string? searchText,
        SortRequest<PrintSummarySortColumn> sortRequest,
        IEnumerable<long>? filterByPrinterIds,
        IEnumerable<Guid>? filterByFilamentIds,
        IReadOnlyCollection<PrintStatus>? statuses,
        long? userId,
        long? currentUserId,
        long? activeWorkspaceId,
        IReadOnlyCollection<Guid>? projectIds = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null)
    {
        if (pagingRequest == null)
        {
            throw new ArgumentNullException(nameof(pagingRequest));
        }

        if (sortRequest == null)
        {
            throw new ArgumentNullException(nameof(sortRequest));
        }

        var printerIdList = filterByPrinterIds?.ToList();
        var filamentIdList = filterByFilamentIds?.ToList();

        IQueryable<Print> printQuery;
        // A userId other than the caller's is a visitor reading that user's public prints;
        // otherwise this is the caller's own list, which is their active workspace's prints.
        var ownView = !(userId.HasValue && userId != currentUserId);
        if (!ownView)
        {
            printQuery = context.Prints
                .Where(p => p.CreatedById == userId)
                .Where(p => p.ViewStatus == Print.PrintViewStatus.Public);

        }
        else
        {
            if (activeWorkspaceId is not { } workspaceId)
            {
                throw new ArgumentException("The caller's own list needs their active workspace.", nameof(activeWorkspaceId));
            }
            printQuery = context.Prints.InWorkspace(workspaceId);
        }

        foreach (var text in PrintSearchPredicate.SplitCriteria(searchText))
        {
            printQuery = printQuery.Where(PrintSearchPredicate.TitleOrNotes(text));
        }

        // Half-open [fromDate, toDate) so adjacent windows never double-count a boundary
        // instant — the same rule the analytics endpoints use.
        if (fromDate.HasValue && toDate.HasValue)
        {
            printQuery = printQuery.Where(p => p.StartDate >= fromDate.Value && p.StartDate < toDate.Value);
        }

        if (statuses != null && statuses.Count > 0)
        {
            printQuery = printQuery.Where(p => statuses.Contains(p.Status));
        }

        // Filter by an of the selected printer ids.
        if (printerIdList != null && printerIdList.Any())
        {
            printQuery = printQuery.Where(p => printerIdList.Contains(p.PrinterId));
        }

        // Filter by any of the selected filament ids.
        if (filamentIdList != null && filamentIdList.Any())
        {
            printQuery = printQuery.Where(p => p.FilamentUsage!.Any(pf => pf.FilamentId.HasValue && filamentIdList.Contains((Guid)pf.FilamentId)));
        }

        if (projectIds != null && projectIds.Count > 0)
        {
            printQuery = printQuery.Where(p => p.ProjectId.HasValue && projectIds.Contains(p.ProjectId.Value));
        }

        if (sortRequest != null)
        {
            if (sortRequest.SortColumn == PrintSummarySortColumn.Title)
            {
                if (sortRequest.SortDirection == SortDirection.Asc)
                {
                    printQuery = printQuery.OrderBy(p => p.Title).ThenByDescending(p => p.CreatedDate);
                }
                else
                {
                    printQuery = printQuery.OrderByDescending(p => p.Title).ThenByDescending(p => p.CreatedDate);
                }
            }
            else if (sortRequest.SortColumn == PrintSummarySortColumn.StartDate)
            {
                if (sortRequest.SortDirection == SortDirection.Asc)
                {
                    printQuery = printQuery.OrderBy(p => p.StartDate).ThenByDescending(p => p.CreatedDate);
                }
                else
                {
                    printQuery = printQuery.OrderByDescending(p => p.StartDate).ThenByDescending(p => p.CreatedDate);
                }
            }
            else if (sortRequest.SortColumn == PrintSummarySortColumn.FilamentUsage)
            {
                // NOTE: This is still problematic - consider computing and storing this value.
                // The same per-print figure the list shows as TotalFilamentWeightMg.
                if (sortRequest.SortDirection == SortDirection.Asc)
                {
                    printQuery = printQuery.OrderBy(PrintMetrics.RowsMgExpr).ThenByDescending(p => p.CreatedDate);
                }
                else
                {
                    printQuery = printQuery.OrderByDescending(PrintMetrics.RowsMgExpr).ThenByDescending(p => p.CreatedDate);
                }
            }
        }

        // Newest first when no sort was asked for. Model binding never passes a null sortRequest:
        // a request without sortColumn arrives with one that names no column. Without an order the
        // database returns whatever its query plan reads first, and pages can repeat or skip prints.
        if (sortRequest is null || !Enum.IsDefined(sortRequest.SortColumn))
        {
            printQuery = printQuery.OrderByDescending(p => p.StartDate).ThenByDescending(p => p.CreatedDate);
        }

        // **KEY CHANGE: Select only the Print IDs first**
        var printIds = await printQuery
            .Select(p => p.Id)
            .Skip((pagingRequest.PageNumber - 1) * pagingRequest.PageSize)
            .Take(pagingRequest.PageSize)
            .ToListAsync();

        var totalCount = await printQuery.CountAsync();

        // **Now load the full data for just these IDs with explicit includes**
        var rows = await LoadSummaryRowsAsync(printIds);

        // **Project to DTO in-memory (more efficient than complex DB projection)**
        var dtos = rows.Select(ToSummary).ToList();

        // What a visitor who is not the creator may see (PrintVisitorRedaction): no external pair
        // (it embeds a connector's instance id), none of the owner's spool data, and no project
        // they could not open. The caller's own list is their workspace's prints, every one of
        // which they may read in full; only a private project from another workspace (a legacy
        // row) is hidden there. Done here, before the controller caches the page, because a
        // cached page is shared and read-only. The cache key includes the caller, so each
        // caller's page is its own: the owner's full page and a visitor's redacted one never
        // share an entry.
        var projectById = rows.Select(r => r.Print).Where(p => p.Project != null).ToDictionary(p => p.Id, p => p.Project!);
        if (ownView)
        {
            foreach (var dto in dtos)
            {
                if (projectById.TryGetValue(dto.Id, out var project)
                    && !Project.IsViewableByNonOwner(project.ViewStatus)
                    && project.WorkspaceId != activeWorkspaceId)
                {
                    dto.ProjectId = null;
                    dto.ProjectName = null;
                }
            }
        }
        var visitor = !ownView && currentUserId is { } visitorId
            ? await workspaceCallers.ForUserAsync(visitorId, null, CancellationToken.None)
            : null;
        foreach (var dto in dtos.Where(d => !ownView && d.CreatedByUserId != currentUserId))
        {
            dto.ExternalSource = null;
            dto.ExternalId = null;
            PrintVisitorRedaction.RedactFilamentUsage(dto.FilamentUsage);

            if (projectById.TryGetValue(dto.Id, out var project)
                && PrintVisitorRedaction.HidesProject(project.ViewStatus, project.WorkspaceId, visitor))
            {
                dto.ProjectId = null;
                dto.ProjectName = null;
            }
        }

        // **Restore original sort order**
        var dtoById = dtos.ToDictionary(d => d.Id);
        var orderedDtos = printIds
            .Select(id => dtoById[id])
            .ToList();

        return new PagedList<PrintSummaryDTO>(
            orderedDtos,
            totalCount,
            pagingRequest.PageNumber,
            pagingRequest.PageSize);
    }

    public async Task<List<PrintStatistic>> GetPrintStatisticsForWorkspace(long workspaceId, DateTimeOffset fromDate, DateTimeOffset toDate)
    {
        return await context.Prints
                        .InWorkspace(workspaceId)
                        .Where(p => p.StartDate >= fromDate && p.StartDate <= toDate)
                        .OrderByDescending(p => p.StartDate)
                        .ThenByDescending(p => p.CreatedDate)
                        .ThenByDescending(p => p.Id)
                        .ProjectTo<PrintStatistic>(mapper.ConfigurationProvider)
                        .AsNoTracking()
                        .ToListAsync();
    }

    public async Task WritePrintReportAsCsvForWorkspace(long workspaceId, Stream destination, CancellationToken cancellationToken = default)
    {
        var prints = context.Prints
                        .InWorkspace(workspaceId)
                        .OrderByDescending(p => p.StartDate).ThenByDescending(p => p.CreatedDate)
                        .ProjectTo<PrintDetailReport>(mapper.ConfigurationProvider)
                        .AsNoTracking();

        // Streamed row-by-row rather than materialized: the export used to hold the whole result
        // set as a List and a second copy as a MemoryStream, so peak memory grew with the user's
        // print count and the buffer landed on the large object heap. Nothing is buffered beyond
        // the writer's own buffer now, which is why the metrics below are tallied as we go.
        var printCount = 0L;
        var counting = new ByteCountingStream(destination);

        using (var operation = telemetry.StartOperation<DependencyTelemetry>("ConvertPrintReportToCsv"))
        {
            // Deliberately not `using`/`await using`: disposing these flushes, and on the failure
            // path a flush is the one thing we must not do. Bytes reaching the response start it,
            // after which the status code and headers are fixed and a fault can no longer be
            // reported as a 500. Both types are pure managed wrappers with no finalizer, so
            // abandoning them on the exception path leaks nothing and discards the buffer — which
            // is exactly the wanted behaviour. The success path disposes explicitly below.
            var writeFile = new StreamWriter(counting, leaveOpen: true);
            var csv = new CsvWriter(writeFile, CultureInfo.InvariantCulture);

            csv.Context.RegisterClassMap<PrintDetailReportMap>();

            // The query executes on the first MoveNextAsync, so it is pulled before a single byte
            // is written. A SQL error, a command timeout or a projection failure therefore still
            // surfaces with the response unstarted and becomes a 500, as it did when the export
            // was fully materialized. Streaming cannot extend that guarantee past the first row:
            // a fault mid-enumeration lands after the response has started and truncates the
            // download instead. See the endpoint for that trade-off.
            await using var rows = prints.AsAsyncEnumerable().GetAsyncEnumerator(cancellationToken);
            var hasRow = await rows.MoveNextAsync();

            // WriteRecords emits the header from the type even for an empty sequence, so it is
            // written unconditionally here to keep an empty export byte-identical to before.
            csv.WriteHeader<PrintDetailReport>();
            await csv.NextRecordAsync();

            while (hasRow)
            {
                csv.WriteRecord(rows.Current);
                await csv.NextRecordAsync();
                printCount++;
                hasRow = await rows.MoveNextAsync();
            }

            // Flushes the CSV buffer through the StreamWriter to the response and disposes the
            // writer it owns. `leaveOpen: true` keeps the caller's stream open.
            await csv.DisposeAsync();
        }

        var metrics = new Dictionary<string, double> { { "PrintCount", printCount }, { "ReportLengthInBytes", counting.BytesWritten } };
        telemetry.TrackEvent("PrintReportExport", metrics: metrics);
    }

    public async Task<Print?> GetPrintById(long id)
    {
        var print = await context.Prints
            .Include(p => p.Printer)
            .Include(p => p.Connection)
            .Include(p => p.Images!)
                .ThenInclude(p => p.File)
            .Include(p => p.Comments!)
                .ThenInclude(p => p.Comment)
            .Include(p => p.FilamentUsage!)
                .ThenInclude(pf => pf.Filament)
            .Where(p => p.Id == id)
            .AsSplitQuery()
            .FirstOrDefaultAsync();

        if (print is not null)
        {
            print.Comments = print.Comments!.OrderBy(c => c.CreatedDate).ThenBy(c => c.Id).ToList();
        }

        return print;
    }

    public Task<Print?> GetPrintForAccessCheck(long id) =>
        context.Prints
            .AsNoTracking()
            .Include(p => p.Printer)
            .Where(p => p.Id == id)
            .FirstOrDefaultAsync();

    public Task<PrintEditors?> GetPrintEditors(long id) =>
        context.Prints
            .AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new PrintEditors(p.CreatedById, p.Printer.UserId, p.Printer.WorkspaceId))
            .FirstOrDefaultAsync();

    public async Task<AddPrintResult> CreatePrint(AddPrintDTO print, long userId, PrintSource sourceCandidate)
    {
        // AddPrintDTO.Validate has already rejected half a pair, so either both are set or neither.
        if (print.ExternalSource is not { } rawSource || print.ExternalId is not { } rawExternalId)
        {
            return new AddPrintResult(await AddPrint(print, userId, sourceCandidate), WasReplayed: false);
        }

        print.ExternalSource = ExternalPrintIds.NormalizeSource(rawSource);
        print.ExternalId = ExternalPrintIds.NormalizeId(rawExternalId);

        if (await ReplayExternalPrint(print, userId) is { } replayed)
        {
            return replayed;
        }

        try
        {
            return new AddPrintResult(await AddPrint(print, userId, sourceCandidate), WasReplayed: false);
        }
        catch (DbUpdateException)
        {
            // A racing create with the same pair won IX_Prints_User_ExternalSource_ExternalId.
            // Drop the failed insert's tracked entities so the lookup reads committed state, then
            // replay the winner. No such print means the failure was something else.
            context.ChangeTracker.Clear();
            if (await ReplayExternalPrint(print, userId) is { } winner)
            {
                return winner;
            }
            throw;
        }
    }

    /// <summary>
    /// The replay half of <see cref="CreatePrint"/>: finds the caller's print for the pair and
    /// applies only the fields a connector owns. Null when the pair is new.
    /// </summary>
    private async Task<AddPrintResult?> ReplayExternalPrint(AddPrintDTO print, long userId)
    {
        var existing = await context.Prints
            .Include(p => p.FilamentUsage)
            .Where(p => p.CreatedById == userId && p.ExternalSource == print.ExternalSource && p.ExternalId == print.ExternalId)
            .AsSplitQuery()
            .FirstOrDefaultAsync();
        if (existing is null)
        {
            return null;
        }

        var previousStatus = existing.Status;
        if (await ApplyConnectorOwnedFields(existing, print, userId))
        {
            existing.UpdatedById = userId;
            if (!CompletePrintDto.IsFinished(previousStatus) && CompletePrintDto.IsFinished(existing.Status))
            {
                // A replay that finishes the print is a finish like /complete's, so it is claimed
                // the same way (#199) and notifies exactly once: an overlapping finish that won
                // the claim has already notified, and this one writes nothing.
                var claimed = await PrintFinishTransition.SaveIfStillUnfinished(context, existing, userId);
                cacheVersionService.InvalidateResourceCaches(userId, await PrinterWorkspaceAsync(existing.PrinterId));
                if (claimed)
                {
                    await printFinishNotifier.NotifyIfJustFinished(existing, previousStatus);
                }
                else
                {
                    context.ChangeTracker.Clear();
                }
            }
            else
            {
                await context.SaveChangesAsync();
                cacheVersionService.InvalidateResourceCaches(userId, await PrinterWorkspaceAsync(existing.PrinterId));
                // A connector that created the print Pending and now reports it running (#235).
                printStartNotifier.NotifyIfJustStarted(existing, previousStatus);
            }
        }

        // Null-forgiven: the row was read a moment ago and replay never deletes it.
        return new AddPrintResult((await GetPrintById(existing.Id))!, WasReplayed: true);
    }

    /// <summary>
    /// Copies status, durations and usage from a replayed create onto the stored print. Everything
    /// else (title, notes, visibility, project…) belongs to the user, who may have edited it
    /// while the print ran, so a replay never touches it. A field the replay omits keeps its value.
    /// Returns whether anything changed.
    /// </summary>
    private async Task<bool> ApplyConnectorOwnedFields(Print existing, AddPrintDTO replay, long userId)
    {
        // A finished print is never reopened: a start call that timed out client-side but landed
        // can be retried after the finish, and must not put the print back to Printing. Nor may it
        // touch anything else: its durations and usage are the start's estimates, and replacing
        // the finished rows would drop the actual amounts, slots and spool links the finish (or
        // /complete) recorded, moving the spool's remaining weight back to the estimate (#191).
        // A finish replayed onto a finished print is not a reopen, and still applies. A replay that
        // omits status arrives undefined and is not a finish either, so it is treated as a start.
        var reopens = existing.Status is not (PrintStatus.Pending or PrintStatus.Printing)
            && (!Enum.IsDefined(replay.Status) || replay.Status is PrintStatus.Pending or PrintStatus.Printing);
        if (reopens)
        {
            return false;
        }

        var changed = false;
        if (Enum.IsDefined(replay.Status) && replay.Status != existing.Status)
        {
            existing.Status = replay.Status;
            changed = true;
        }

        changed |= SetIfSupplied(replay.PrintTimeInSeconds, v => existing.PrintTimeInSeconds = v, existing.PrintTimeInSeconds);
        changed |= SetIfSupplied(replay.EstimatedPrintTimeInSeconds, v => existing.EstimatedPrintTimeInSeconds = v, existing.EstimatedPrintTimeInSeconds);
        changed |= SetIfSupplied(replay.FilamentUsageMg, v => existing.FilamentUsageMg = v, existing.FilamentUsageMg);
        changed |= SetIfSupplied(replay.EstimatedFilamentUsageMg, v => existing.EstimatedFilamentUsageMg = v, existing.EstimatedFilamentUsageMg);

        if (replay.FilamentUsage is { Count: > 0 } rows)
        {
            var replayed = mapper.Map<List<PrintFilament>>(rows);
            // A spool the user linked to a row since the first create stays: the replay is the
            // connector's same start, and its rows still have no spool for that slot (#128).
            foreach (var row in replayed.Where(r => (r.FilamentId is null || r.FilamentId == Guid.Empty) && r.Slot is not null))
            {
                row.FilamentId = existing.FilamentUsage!
                    .FirstOrDefault(r => r.Slot == row.Slot && r.FilamentId is not null)?.FilamentId
                    ?? row.FilamentId;
            }
            await ReplaceUsageRows(existing, replayed, userId);
            changed = true;
        }

        return changed;

        static bool SetIfSupplied(int? value, Action<int?> set, int? current)
        {
            if (value is null || value == current)
            {
                return false;
            }
            set(value);
            return true;
        }
    }

    /// <summary>
    /// Swaps every usage row on <paramref name="existing"/> for <paramref name="newRows"/>. Remaining
    /// filament is derived from the rows, so a replacement moves inventory by the net difference.
    /// Throws <see cref="UserCannotAccessFilamentException"/> before changing anything when a row
    /// names a filament the user does not own.
    /// </summary>
    private async Task ReplaceUsageRows(Print existing, List<PrintFilament> newRows, long userId)
    {
        foreach (var row in newRows)
        {
            // Fresh keys: the rows being replaced are still tracked under theirs, and a
            // caller resending the same row ids would otherwise collide with them.
            row.Id = Guid.NewGuid();
            row.PrintId = existing.Id;
            if (row.FilamentId == default(Guid))
            {
                row.FilamentId = null;
            }
        }

        if (!await CanUseSpoolsOnPrinterAsync(userId, existing.PrinterId, newRows.Select(r => r.FilamentId).OfType<Guid>()))
        {
            throw new UserCannotAccessFilamentException();
        }

        context.PrintFilament.RemoveRange(existing.FilamentUsage!);
        // Added explicitly: discovered through the navigation, a row with a key already set
        // is taken for an existing one and saved as an UPDATE that matches nothing.
        context.PrintFilament.AddRange(newRows);
        existing.FilamentUsage = newRows;
        await UpdateFilamentUsageWeights(existing);
    }

    /// <summary>
    /// Add Print
    /// </summary>
    /// <param name="print">The Print to add</param>
    /// <param name="userId">The user adding the print</param>
    /// <param name="sourceCandidate">How the caller reached the API; see <see cref="IPrintService.AddPrint"/>.</param>
    /// <returns></returns>
    public async Task<Print> AddPrint(AddPrintDTO print, long userId, PrintSource sourceCandidate = PrintSource.Web)
    {
        var newPrint = mapper.Map<Print>(print);

        var printer = await context.Printers
            .Include(p => p.LoadedFilaments)
            .Where(p => p.Id == print.PrinterId)
            .AsSplitQuery()
            .FirstOrDefaultAsync();
        if (printer == null)
        {
            throw new UserCannotAccessPrinterException();
        }
        newPrint.Printer = printer;

        // Creating a print takes CreatePrint in the printer's workspace. A non-member and a
        // Viewer both get today's answer for a printer that is not theirs.
        if (!workspaceAccess.Can(await RolesAsync(userId), printer.WorkspaceId, WorkspaceAction.CreatePrint))
        {
            throw new UserCannotAccessPrinterException();
        }

        foreach (var filament in newPrint.FilamentUsage!)
        {
            if (filament.FilamentId.HasValue && filament.FilamentId == default(Guid))
                filament.FilamentId = null;
        }

        // Only the caller's own connection links; any other id is ignored rather than rejected,
        // so a print is never lost because its agent has not registered yet.
        if (!string.IsNullOrWhiteSpace(print.ConnectionInstanceId))
        {
            var instanceId = print.ConnectionInstanceId.Trim();
            var connection = await context.Connections
                .Where(c => c.UserId == userId && c.InstanceId == instanceId)
                .Select(c => new { c.Id, c.Kind })
                .FirstOrDefaultAsync();
            newPrint.ConnectionId = connection?.Id;

            // A connector's own credential records which adapter it is (printlog-bridge#82).
            if (sourceCandidate == PrintSource.ApiKey && Connection.PrintSourceForKind(connection?.Kind) is { } kindSource)
            {
                sourceCandidate = kindSource;
            }
        }

        var filamentIdsToCheck = newPrint.FilamentUsage!
            .Select(f => f.FilamentId)
            .OfType<Guid>();

        if (!await CanUseSpoolsOnPrinterAsync(userId, printer.Id, filamentIdsToCheck))
        {
            throw new UserCannotAccessFilamentException();
        }

        // The != default exclusion is redundant with the normalisation loop above, which has
        // already turned every empty GUID into a null. Kept anyway: it is free, and it stops
        // this list from silently admitting Guid.Empty if that loop ever moves.
        var newLoadedFilamentIds = newPrint.FilamentUsage!
            .Select(filament => filament.FilamentId)
            .OfType<Guid>()
            .Where(id => id != default);

        // A print's spools become the printer's loaded list. Not on a multi-slot printer: there
        // the slots say what is loaded, and replacing them with one print's spools would unload
        // every tool the print did not use. Nor when the print links no spool (a connector that
        // doesn't know what's loaded, printlog-bridge#128): an empty list would unload them all.
        if (newPrint.Printer.SlotCount <= 1 && newLoadedFilamentIds.Any())
        {
            await printerService.setLoadedFilament(newPrint.Printer.Id, newLoadedFilamentIds);
        }


        await UpdateFilamentUsageWeights(newPrint);

        newPrint.CreatedById = userId;
        newPrint.UpdatedById = userId;

        await ApplyProvenance(newPrint, print.CuraSettingId, userId, sourceCandidate);

        // Resolve project assignment
        if (print.ProjectId.HasValue)
        {
            if (!await ProjectFitsPrinterAsync(userId, print.ProjectId.Value, newPrint.Printer.Id))
                throw new DoesNotExistException();
            newPrint.ProjectId = print.ProjectId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(print.NewProjectName))
        {
            // Made in the printer's workspace, where the print it is made for lives.
            var newProject = new Project
            {
                Id = Guid.NewGuid(),
                Name = print.NewProjectName.Trim(),
                Status = Project.ProjectStatus.InProgress,
                ViewStatus = Project.ProjectViewStatus.Private,
                CreatedById = userId,
                UpdatedById = userId,
                WorkspaceId = newPrint.Printer.WorkspaceId,
            };
            context.Projects.Add(newProject);
            newPrint.ProjectId = newProject.Id;
        }

        context.Prints.Add(newPrint);
        await context.SaveChangesAsync();
        printStartNotifier.NotifyIfJustStarted(newPrint, previousStatus: null);
        // Null-forgiven: the print was just persisted, so the re-read always finds it.
        return (await GetPrintById(newPrint.Id))!;
    }

    /// <summary>
    /// Sets <see cref="Print.Source"/>, <see cref="Print.Slicer"/> and <see cref="Print.SlicerVersion"/>.
    /// A Cura setting the user owns marks the print as a slicer-plugin upload and wins over the
    /// caller's candidate. Any other id (purged by retention, or another account's) is ignored
    /// so the print still saves.
    /// </summary>
    private async Task ApplyProvenance(Print newPrint, Guid? curaSettingId, long userId, PrintSource sourceCandidate)
    {
        newPrint.Source = sourceCandidate;

        if (curaSettingId is not { } settingId)
        {
            return;
        }

        var setting = await context.CuraSettings
            .Where(s => s.Id == settingId && s.UserId == userId)
            .Select(s => new { s.Slicer, s.CuraVersion })
            .AsNoTracking()
            .FirstOrDefaultAsync();
        if (setting is null)
        {
            return;
        }

        newPrint.Source = PrintSource.SlicerPlugin;
        newPrint.Slicer = SlicerNames.Normalize(setting.Slicer);
        newPrint.SlicerVersion = setting.CuraVersion is { Length: > 50 } v ? v[..50] : setting.CuraVersion;
    }

    public async Task<CreatePrintResult> CreatePrintForMcp(
        long userId, string? title, long printerId, PrintStatus status,
        DateTimeOffset? startedAt, int? durationSeconds, int? estimatedDurationSeconds,
        string? notes, Guid? projectId, string? fileName, string? url,
        Print.PrintViewStatus? viewStatus, bool? allowComments, bool? allowFileDownloads,
        IReadOnlyList<MaterialUsageInput> materials, string idempotencyKey, CancellationToken ct)
    {
        const string toolName = "create_print";

        // Canonicalize ONCE, before both hashing and persistence. The fingerprint decides whether
        // two calls are "the same request", so anything it normalizes away must also be normalized
        // in what we store — otherwise the hash asserts an equivalence the stored row contradicts.
        title = title?.Trim();
        notes = notes?.Trim();
        fileName = fileName?.Trim();
        url = url?.Trim();
        materials = materials.Select(m => m with { Notes = m.Notes?.Trim() }).ToList();

        var fingerprint = McpRequestFingerprint.ComputeCreatePrint(
            title, printerId, status, startedAt, durationSeconds, estimatedDurationSeconds,
            notes, projectId, fileName, url, viewStatus, allowComments, allowFileDownloads, materials);

        var replay = await FindIdempotentPrint(userId, toolName, idempotencyKey, fingerprint, ct);
        if (replay != null)
        {
            return replay;
        }

        // A printer outside the caller's workspaces and a missing one surface the same NotFound
        // (no existence oracle); a member whose role cannot create prints there is forbidden.
        var roles = await RolesAsync(userId, ct);
        var printer = await context.Printers
            .InWorkspaces(roles.WorkspaceIds)
            .FirstOrDefaultAsync(p => p.Id == printerId, ct);
        if (printer == null)
        {
            throw McpToolException.NotFound("Printer not found.");
        }
        if (!workspaceAccess.Can(roles, printer.WorkspaceId, WorkspaceAction.CreatePrint))
        {
            throw McpToolException.Forbidden("Your role in this workspace cannot log prints.");
        }

        if (projectId.HasValue && !await ProjectFitsPrinterAsync(userId, projectId.Value, printer.Id, ct))
        {
            throw McpToolException.NotFound("Project not found.");
        }

        var materialIds = materials.Select(m => m.MaterialId).ToList();
        if (materialIds.Count != materialIds.Distinct().Count())
        {
            throw McpToolException.InvalidArguments("Each material may appear at most once in a print.");
        }
        if (materialIds.Count > 0 && !await CanUseSpoolsOnPrinterAsync(userId, printer.Id, materialIds, ct))
        {
            throw McpToolException.NotFound("Material not found.");
        }
        await RequireMcpConvertibleUsage(materials, userId, ct); // validate BEFORE building/persisting

        var newPrint = new Print
        {
            Title = title,
            Status = status,
            PrinterId = printerId,
            StartDate = startedAt,
            PrintTimeInSeconds = durationSeconds,
            EstimatedPrintTimeInSeconds = estimatedDurationSeconds,
            Notes = notes,
            FileName = fileName,
            Url = url,
            ProjectId = projectId,
            CreatedById = userId,
            UpdatedById = userId,
            FilamentUsage = materials.Select(ToPrintFilament).ToList(),
            Source = PrintSource.Mcp,
            // The same pair a connector's print carries (#144), so the prints unique index backs
            // this key as well as IX_McpIdempotencyRecords_User_Tool_Key. The record still holds
            // the fingerprint that tells a retry from a key reused with different arguments.
            ExternalSource = ExternalPrintIds.McpSource,
            ExternalId = idempotencyKey,
        };

        await ApplyMcpPrintDefaults(newPrint, viewStatus, allowComments, allowFileDownloads, userId, ct);
        await UpdateFilamentUsageWeights(newPrint);

        try
        {
            // SqlServerRetryingExecutionStrategy forbids user-initiated transactions unless they
            // run inside an execution strategy, so the whole tx is the retriable unit.
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                using var tx = await context.Database.BeginTransactionAsync(ct);
                context.Prints.Add(newPrint);
                await context.SaveChangesAsync(ct);

                context.McpIdempotencyRecords.Add(
                    McpIdempotencyRecordFactory.ForPrint(userId, idempotencyKey, fingerprint, newPrint.Id));
                await context.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            });
        }
        catch (DbUpdateException)
        {
            // Possible unique-index race: another identical call created the print first. The
            // transaction has rolled back but the failed Added entities are still tracked; clear
            // them so the recovery query reads only committed state, then replay the winner's
            // result. If there is no such record the failure was something else, so rethrow.
            context.ChangeTracker.Clear();
            // Fingerprint match -> replay the winner's result; a mismatch throws conflict inside.
            var concurrent = await FindIdempotentPrint(userId, toolName, idempotencyKey, fingerprint, ct);
            if (concurrent != null)
            {
                return concurrent;
            }
            throw;
        }

        cacheVersionService.InvalidateResourceCaches(userId, printer.WorkspaceId);
        printStartNotifier.NotifyIfJustStarted(newPrint, previousStatus: null);
        return await BuildCreatePrintResult(newPrint.Id, wasReplayed: false, userId, ct);
    }

    private async Task<CreatePrintResult?> FindIdempotentPrint(
        long userId, string toolName, string key, string fingerprint, CancellationToken ct)
    {
        var record = await context.McpIdempotencyRecords
            .FirstOrDefaultAsync(r => r.UserId == userId && r.ToolName == toolName && r.IdempotencyKey == key, ct);
        if (record == null)
        {
            return null;
        }

        // A key reused with a DIFFERENT payload is a caller bug, not a retry: replaying the old
        // print would silently discard the new arguments. A null fingerprint is a legacy record
        // with no stored payload to compare, so it replays unconditionally.
        if (record.RequestFingerprint != null && record.RequestFingerprint != fingerprint)
        {
            throw McpToolException.Conflict("This idempotency key was already used with different arguments.");
        }

        // The record is scoped by ToolName, so a create_print row always carries a print id. A
        // null here means the row is corrupt, not that another tool owns it — treat it exactly
        // like a dangling reference rather than dereferencing it.
        // Short-circuit order is load-bearing: the null test stays on the left so the query is
        // still skipped entirely when the id is absent.
        if (record.CreatedPrintId is not { } createdPrintId
            || !await context.Prints.InWorkspaces((await RolesAsync(userId, ct)).WorkspaceIds).AnyAsync(p => p.Id == createdPrintId, ct))
        {
            throw McpToolException.NotFound("The prior result for this idempotency key no longer exists.");
        }

        return await BuildCreatePrintResult(createdPrintId, wasReplayed: true, userId, ct);
    }

    /// <summary>
    /// Builds the entity row from an input row. Source/EstimatedSource are non-nullable enums on
    /// the entity, so each is assigned only when its input pair is present; otherwise the entity
    /// default (0) stands and the paired amount fields stay null, which downstream code reads as
    /// "unset". Length/Volume overflow safety is enforced on the input rows by
    /// RequireMcpConvertibleUsage, which runs before this in the create/update flow.
    /// </summary>
    private static PrintFilament ToPrintFilament(MaterialUsageInput m)
    {
        var pf = new PrintFilament { FilamentId = m.MaterialId, Notes = m.Notes };

        if (m.Source.HasValue && m.Amount.HasValue)
        {
            pf.Source = (PrintFilament.SourceMeasurement)(int)m.Source.Value;
            switch (m.Source.Value)
            {
                case McpMeasurementSource.Weight:
                    pf.AmountMg = checked((int)Math.Round(m.Amount.Value * 1000.0)); // g -> mg
                    break;
                case McpMeasurementSource.Length:
                    pf.LengthInM = m.Amount.Value / 1000.0; // mm -> m
                    break;
                case McpMeasurementSource.Volume:
                    pf.VolumeMl = m.Amount.Value; // ml
                    break;
            }
        }

        if (m.EstimatedSource.HasValue && m.EstimatedAmount.HasValue)
        {
            pf.EstimatedSource = (PrintFilament.SourceMeasurement)(int)m.EstimatedSource.Value;
            switch (m.EstimatedSource.Value)
            {
                case McpMeasurementSource.Weight:
                    pf.EstimatedAmountMg = checked((int)Math.Round(m.EstimatedAmount.Value * 1000.0));
                    break;
                case McpMeasurementSource.Length:
                    pf.EstimatedLengthInM = m.EstimatedAmount.Value / 1000.0; // mm -> m
                    break;
                case McpMeasurementSource.Volume:
                    pf.EstimatedVolumeMl = m.EstimatedAmount.Value; // ml
                    break;
            }
        }

        return pf;
    }

    /// <summary>
    /// MCP-only pre-persist convertibility guard, validated on the INPUT rows (native units:
    /// Weight=g, Length=mm, Volume=ml). Requirement per source: Weight=none; Volume=density;
    /// Length=density+diameter (finite &amp; &gt; 0). Converted milligrams must be finite and in
    /// (0, int.MaxValue]. Rejects with invalid_arguments instead of overflowing or throwing.
    /// </summary>
    private async Task RequireMcpConvertibleUsage(
        IReadOnlyList<MaterialUsageInput> rows, long userId, CancellationToken ct)
    {
        var ids = rows.Select(r => r.MaterialId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var map = await context.Filaments
            .Where(f => ids.Contains(f.Id))
            .Include(f => f.MaterialCategory)
            .AsNoTracking()
            .ToDictionaryAsync(f => f.Id, ct);

        foreach (var row in rows)
        {
            if (!map.TryGetValue(row.MaterialId, out var f))
            {
                // Ownership/existence is enforced separately; a missing map entry means the row
                // will already have been rejected as not_found. Fail closed here regardless.
                throw McpToolException.NotFound("Material not found.");
            }
            // Restated here rather than relied upon from PrintLogWriteTools.ValidateUsageRow:
            // that runs in the tool layer, and this service is reachable without it. Without
            // this, a half-populated pair reaches the dereferences below and throws
            // InvalidOperationException instead of reporting invalid_arguments.
            if (row.Source.HasValue != row.Amount.HasValue)
            {
                throw McpToolException.InvalidArguments("A material row's source and amount must be provided together.");
            }
            if (row.EstimatedSource.HasValue != row.EstimatedAmount.HasValue)
            {
                throw McpToolException.InvalidArguments("A material row's estimatedSource and estimatedAmount must be provided together.");
            }
            if (row.Source is { } source && row.Amount is { } amount)
            {
                RequireConvertible(source, amount, f);
            }
            if (row.EstimatedSource is { } estimatedSource && row.EstimatedAmount is { } estimatedAmount)
            {
                RequireConvertible(estimatedSource, estimatedAmount, f);
            }
        }
    }

    private static void RequireConvertible(McpMeasurementSource source, double amountInSourceUnit, Filament f)
    {
        bool requiresDensity = source != McpMeasurementSource.Weight;
        bool requiresDiameter = source == McpMeasurementSource.Length;

        if (requiresDensity && !(double.IsFinite(f.MaterialDensityGramPerCubicCm) && f.MaterialDensityGramPerCubicCm > 0))
        {
            throw McpToolException.InvalidArguments(
                "This material cannot record usage measured by that unit (missing density).");
        }
        if (requiresDiameter && !(f.DiameterMm.HasValue && double.IsFinite(f.DiameterMm.Value) && f.DiameterMm.Value > 0))
        {
            throw McpToolException.InvalidArguments(
                "This material cannot record usage measured by length (missing diameter).");
        }

        // Must apply the SAME rounding the persistence path applies, or a positive amount that
        // rounds to 0 mg passes validation and is then stored as zero — which every read path
        // treats as "unset" and silently replaces with the estimate. The Length/Volume helpers
        // already round internally (matching UpdateFilamentUsageWeights); Weight is rounded here
        // exactly as ToPrintFilament rounds it.
        double mg = source switch
        {
            // amountInSourceUnit is mm here; GetAmountMgFromLength expects meters -> divide once.
            // requiresDiameter is exactly `source == Length`, so the guard above already threw
            // unless DiameterMm was present. Stated as a throwing fallback rather than a `when`
            // clause: a `when` would fall through to the Weight arm below and convert
            // millimetres as if they were grams, which is worse than failing.
            McpMeasurementSource.Length => GetAmountMgFromLength(
                amountInSourceUnit / 1000.0,
                f.DiameterMm ?? throw new InvalidOperationException(
                    "A Length source reached conversion without a diameter; the guard above should have rejected it."),
                f.MaterialDensityGramPerCubicCm),
            McpMeasurementSource.Volume => GetAmountMgFromVolume(
                amountInSourceUnit, f.MaterialDensityGramPerCubicCm),
            _ => Math.Round(amountInSourceUnit * 1000.0), // g -> mg
        };

        // 1 mg is the smallest recordable amount: below that the column cannot represent it.
        if (!double.IsFinite(mg) || mg < 1 || mg > int.MaxValue)
        {
            throw McpToolException.InvalidArguments("A material usage amount is out of the recordable range.");
        }
    }

    /// <summary>
    /// Applies the caller's explicit visibility/social choices, falling back to the user's saved
    /// defaults and finally to the safe defaults (Private, no comments, no downloads). A stored
    /// setting that is malformed — or numerically parseable but not a DEFINED enum member — falls
    /// back rather than persisting a nonsense visibility.
    /// </summary>
    private async Task ApplyMcpPrintDefaults(
        Print print, Print.PrintViewStatus? viewStatus, bool? allowComments, bool? allowFileDownloads,
        long userId, CancellationToken ct)
    {
        const int defaultViewStatusTypeId = 1;   // Prints_DefaultPrintViewStatus
        const int lastAllowCommentsTypeId = 3;   // Prints_LastSelectedAllowComments

        if (viewStatus.HasValue)
        {
            print.ViewStatus = viewStatus.Value;
        }
        else
        {
            print.ViewStatus = Print.PrintViewStatus.Private;
            var s = await context.UserSettings.AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == userId && u.UserSettingTypeId == defaultViewStatusTypeId, ct);
            if (s?.Value is { } v && Enum.TryParse<Print.PrintViewStatus>(v, out var parsed) && Enum.IsDefined(parsed))
            {
                print.ViewStatus = parsed;
            }
        }

        if (allowComments.HasValue)
        {
            print.AllowComments = allowComments.Value;
        }
        else
        {
            print.AllowComments = false;
            var s = await context.UserSettings.AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == userId && u.UserSettingTypeId == lastAllowCommentsTypeId, ct);
            if (s?.Value is { } v && bool.TryParse(v, out var parsed))
            {
                print.AllowComments = parsed;
            }
        }

        print.AllowFileDownloads = allowFileDownloads ?? false;
    }

    private async Task<CreatePrintResult> BuildCreatePrintResult(
        long printId, bool wasReplayed, long userId, CancellationToken ct)
    {
        var detail = await GetOwnPrintDetailForMcp(await RolesAsync(userId, ct), printId, ct)
            ?? throw McpToolException.NotFound("Print not found.");
        return new CreatePrintResult(detail, wasReplayed, await BuildMaterialRemaining(printId, userId, ct));
    }

    private async Task<IReadOnlyList<MaterialRemaining>> BuildMaterialRemaining(
        long printId, long userId, CancellationToken ct)
    {
        var materialIds = await context.PrintFilament.AsNoTracking()
            .Where(pf => pf.PrintId == printId && pf.FilamentId.HasValue)
            // Guarded by the Where above. This is an EF expression tree translated to SQL and
            // never dereferenced in process, so ! is the only permitted fix here - an OfType
            // or pattern rewrite would change the translation.
            .Select(pf => pf.FilamentId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var remaining = new List<MaterialRemaining>();
        var caller = await workspaceCallers.ForUserAsync(userId, null, ct);
        foreach (var id in materialIds)
        {
            remaining.Add(new MaterialRemaining(id, await filamentService.GetRemainingGramsForMcp(caller, id, ct)));
        }
        return remaining;
    }

    public async Task<PrintDetailResult> UpdateOwnPrintForMcp(
        long userId, long printId, string? title, PrintStatus? status, string? notes, DateTimeOffset? startedAt,
        long? printerId, int? durationSeconds, int? estimatedDurationSeconds, string? fileName, string? url,
        Print.PrintViewStatus? viewStatus, bool? allowComments, bool? allowFileDownloads,
        Guid? projectId, bool materialsProvided, IReadOnlyList<MaterialUsageInput>? materials,
        ISet<string> clearFields, CancellationToken ct)
    {
        var roles = await RolesAsync(userId, ct);
        var print = await context.Prints
            .Include(p => p.FilamentUsage)
            .Include(p => p.Printer)
            .InWorkspaces(roles.WorkspaceIds)
            .FirstOrDefaultAsync(p => p.Id == printId, ct);
        if (print == null)
        {
            throw McpToolException.NotFound("Print not found.");
        }
        if (!CanEditPrint(roles, print.Printer.WorkspaceId, print.CreatedById))
        {
            throw McpToolException.Forbidden("Your role in this workspace cannot change this print.");
        }

        // Canonicalize to the same form create_print stores, so a field's value does not depend on
        // which tool last wrote it. materials stays null when the caller omitted it entirely.
        title = title?.Trim();
        notes = notes?.Trim();
        fileName = fileName?.Trim();
        url = url?.Trim();
        materials = materials?.Select(m => m with { Notes = m.Notes?.Trim() }).ToList();

        // ---- Validate everything first: a rejected edit must leave the print untouched. ----
        void Guard(string field, bool isSet)
        {
            if (isSet && clearFields.Contains(field))
            {
                throw McpToolException.InvalidArguments($"'{field}' cannot be both set and cleared.");
            }
        }
        Guard("fileName", fileName != null);
        Guard("url", url != null);
        Guard("notes", notes != null);
        Guard("startedAt", startedAt.HasValue);
        Guard("durationSeconds", durationSeconds.HasValue);
        Guard("estimatedDurationSeconds", estimatedDurationSeconds.HasValue);
        Guard("projectId", projectId.HasValue);

        // A print stays in its workspace: another printer must be in the same one.
        if (printerId.HasValue && await PrinterWorkspaceAsync(printerId.Value, ct) is var targetWorkspaceId
            && (targetWorkspaceId == null || targetWorkspaceId != print.Printer.WorkspaceId))
        {
            throw McpToolException.NotFound("Printer not found.");
        }
        var resultingPrinterId = printerId ?? print.PrinterId;
        if (projectId.HasValue && !await ProjectFitsPrinterAsync(userId, projectId.Value, resultingPrinterId, ct))
        {
            throw McpToolException.NotFound("Project not found.");
        }
        if (printerId.HasValue && !projectId.HasValue && !clearFields.Contains("projectId")
            && print.ProjectId is { } keptProjectId
            && !await ProjectFitsPrinterAsync(userId, keptProjectId, resultingPrinterId, ct))
        {
            throw McpToolException.InvalidArguments(
                "The print's project is in another workspace than that printer. Clear projectId or pass a project in the printer's workspace.");
        }
        if (materialsProvided)
        {
            // materialsProvided is the caller's assertion that materials is populated; flow
            // analysis cannot relate the two parameters. Both dereferences of `materials` in
            // this method sit behind that flag.
            var mids = materials!.Select(m => m.MaterialId).ToList();
            if (mids.Count != mids.Distinct().Count())
            {
                throw McpToolException.InvalidArguments("Each material may appear at most once.");
            }
            if (mids.Count > 0 && !await CanUseSpoolsOnPrinterAsync(userId, printerId ?? print.PrinterId, mids, ct))
            {
                throw McpToolException.NotFound("Material not found.");
            }
            await RequireMcpConvertibleUsage(materials!, userId, ct);
        }

        // ---- Mutate. ----
        if (title != null)
        {
            print.Title = title;
        }
        if (status.HasValue)
        {
            print.Status = status.Value;
        }
        if (viewStatus.HasValue)
        {
            print.ViewStatus = viewStatus.Value;
        }
        if (allowComments.HasValue)
        {
            print.AllowComments = allowComments.Value;
        }
        if (allowFileDownloads.HasValue)
        {
            print.AllowFileDownloads = allowFileDownloads.Value;
        }
        if (printerId.HasValue)
        {
            print.PrinterId = printerId.Value;
        }

        if (notes != null) { print.Notes = notes; } else if (clearFields.Contains("notes")) { print.Notes = null; }
        if (fileName != null) { print.FileName = fileName; } else if (clearFields.Contains("fileName")) { print.FileName = null; }
        if (url != null) { print.Url = url; } else if (clearFields.Contains("url")) { print.Url = null; }
        if (startedAt.HasValue) { print.StartDate = startedAt; } else if (clearFields.Contains("startedAt")) { print.StartDate = null; }
        if (durationSeconds.HasValue) { print.PrintTimeInSeconds = durationSeconds; } else if (clearFields.Contains("durationSeconds")) { print.PrintTimeInSeconds = null; }
        if (estimatedDurationSeconds.HasValue) { print.EstimatedPrintTimeInSeconds = estimatedDurationSeconds; } else if (clearFields.Contains("estimatedDurationSeconds")) { print.EstimatedPrintTimeInSeconds = null; }
        if (projectId.HasValue) { print.ProjectId = projectId; } else if (clearFields.Contains("projectId")) { print.ProjectId = null; }

        if (materialsProvided)
        {
            context.PrintFilament.RemoveRange(print.FilamentUsage!);
            print.FilamentUsage = materials!.Select(ToPrintFilament).ToList();
            await UpdateFilamentUsageWeights(print);
        }

        print.UpdatedById = userId;
        await context.SaveChangesAsync(ct);
        cacheVersionService.InvalidateResourceCaches(userId, print.Printer.WorkspaceId);

        return await GetOwnPrintDetailForMcp(roles, printId, ct)
            ?? throw McpToolException.NotFound("Print not found.");
    }

    public async Task<Print> UpdatePrint(long id, PutPrintDetailDto dto, long userId)
    {
        var existingPrint = await GetPrintById(id);

        if (existingPrint == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        var printWorkspaceId = existingPrint.Printer.WorkspaceId;
        var slotsWithSpool = SlotsWithSpool(existingPrint);
        var ownRowIds = ChildRows.IdsOf(existingPrint.FilamentUsage, r => r.Id);
        var updatedPrint = mapper.Map<PutPrintDetailDto, Print>(dto, existingPrint);

        // A row id this print does not have (another user's row, or one a PATCH has since
        // replaced) is a new row of this print, never an update of the row it names.
        ChildRows.AddUnowned(context, updatedPrint.FilamentUsage!, ownRowIds, r => r.Id, (r, id) =>
        {
            r.Id = id;
            r.PrintId = updatedPrint.Id;
        });

        var printer = await context.Printers.FindAsync(dto.PrinterId);
        updatedPrint.Printer = printer!;

        // A print stays in its workspace: the printer must be in the one the print was in. The
        // controller has already checked the caller may edit the print there.
        // Null-forgiven: an unknown PrinterId already threw here before nullable analysis was
        // enabled, and it fails closed either way. Returning a clean not-found instead is a
        // behaviour change, tracked in #57.
        if (printer!.WorkspaceId == null || printer.WorkspaceId != printWorkspaceId)
        {
            throw new UserCannotAccessPrinterException();
        }

        foreach (var filament in updatedPrint.FilamentUsage!)
        {
            if (filament.FilamentId.HasValue && filament.FilamentId == default(Guid))
                filament.FilamentId = null;
        }

        var updatedFilamentIdsToCheck = updatedPrint.FilamentUsage!
            .Select(f => f.FilamentId)
            .OfType<Guid>();

        if (!await CanUseSpoolsOnPrinterAsync(userId, dto.PrinterId, updatedFilamentIdsToCheck))
        {
            throw new UserCannotAccessFilamentException();
        }

        await UpdateFilamentUsageWeights(updatedPrint);

        updatedPrint.UpdatedById = userId;

        // Resolve project assignment
        if (dto.ProjectId.HasValue)
        {
            if (!await ProjectFitsPrinterAsync(userId, dto.ProjectId.Value, printer.Id))
                throw new DoesNotExistException();
            updatedPrint.ProjectId = dto.ProjectId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(dto.NewProjectName))
        {
            // Made in the printer's workspace, as AddPrint does.
            var newProject = new Project
            {
                Id = Guid.NewGuid(),
                Name = dto.NewProjectName.Trim(),
                Status = Project.ProjectStatus.InProgress,
                ViewStatus = Project.ProjectViewStatus.Private,
                CreatedById = userId,
                UpdatedById = userId,
                WorkspaceId = printer.WorkspaceId,
            };
            context.Projects.Add(newProject);
            updatedPrint.ProjectId = newProject.Id;
        }
        else
        {
            // Explicit null clears the project assignment
            updatedPrint.ProjectId = dto.ProjectId; // null
        }

        await LoadPickedSpools(updatedPrint, slotsWithSpool);

        context.Entry(updatedPrint).State = EntityState.Modified;

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!PrintExists(id))
            {
                throw new DoesNotExistException();
            }
            else
            {
                throw;
            }
        }

        telemetry.TrackEvent("PrintEdit");

        // Null-forgiven: the print was just persisted, so the re-read always finds it.
        return (await GetPrintById(updatedPrint.Id))!;
    }

    /// <summary>
    /// Unlinks every usage row of <paramref name="print"/> whose spool <paramref name="userId"/>
    /// does not own, keeping its figures. Such a row predates the ownership checks (a print event
    /// charged a spool loaded on the printer without one); <c>/complete</c> matches rows by id or
    /// slot, so it would otherwise write a measurement onto that spool. Run before the merge, so
    /// the row is an unlinked one the measurement can still land on; the merge itself only links
    /// spools the request names, which were checked. Refusing instead would leave a connector's
    /// completion failing on every retry over a row it cannot see.
    /// </summary>
    private async Task DetachSpoolsNotOwnedBy(Print print, long userId)
    {
        var linked = print.FilamentUsage!.Select(r => r.FilamentId).OfType<Guid>().Distinct().ToList();
        if (linked.Count == 0)
        {
            return;
        }

        // Spools in the print's workspace stay linked; any other is a row the caller cannot see.
        var workspaceId = await PrinterWorkspaceAsync(print.PrinterId);
        var owned = await context.Filaments
            .Where(f => linked.Contains(f.Id) && f.WorkspaceId != null && f.WorkspaceId == workspaceId)
            .Select(f => f.Id)
            .ToListAsync();
        foreach (var row in print.FilamentUsage!.Where(r => r.FilamentId is { } id && !owned.Contains(id)))
        {
            row.FilamentId = null;
            row.Filament = null;
        }
    }

    /// <summary>The slots of <paramref name="print"/> whose row has a spool.</summary>
    private static HashSet<int> SlotsWithSpool(Print print) =>
        (print.FilamentUsage ?? [])
            .Where(r => r.FilamentId is not null && r.Slot is not null)
            .Select(r => r.Slot!.Value)
            .ToHashSet();

    /// <summary>
    /// Loads the spool the user picked for a row on its slot (printlog-bridge#128): a row with a
    /// slot whose slot had no spool before the edit (an "Other" row a connector created). Only on
    /// a printer with more than one slot, where the slots say what is loaded (one with fewer keeps
    /// the create's rule), and only for a print still printing or the printer's latest, so editing
    /// an old print never changes what is loaded now.
    /// </summary>
    private async Task LoadPickedSpools(Print print, IReadOnlySet<int> slotsWithSpool)
    {
        var picked = (print.FilamentUsage ?? [])
            .Where(r => r.FilamentId is not null && r.Slot is { } slot && !slotsWithSpool.Contains(slot))
            .ToList();
        if (picked.Count == 0)
        {
            return;
        }

        var printer = await context.Printers.FirstOrDefaultAsync(p => p.Id == print.PrinterId);
        if (printer == null || printer.SlotCount <= 1)
        {
            return;
        }

        // The latest by start date; a print with none (logged by hand without one) is the latest
        // when it was logged last.
        var current = print.Status == PrintStatus.Printing
            || (print.StartDate is { } started
                ? !await context.Prints.AnyAsync(p =>
                    p.PrinterId == print.PrinterId && p.Id != print.Id && p.StartDate > started)
                : !await context.Prints.AnyAsync(p => p.PrinterId == print.PrinterId && p.Id > print.Id));
        if (!current)
        {
            return;
        }

        foreach (var row in picked.Where(r => r.Slot < printer.SlotCount).DistinctBy(r => r.Slot))
        {
            var slot = row.Slot!.Value;
            var label = await context.PrinterFilament
                .Where(pf => pf.PrinterId == printer.Id && pf.Slot == slot)
                .Select(pf => pf.SlotLabel)
                .FirstOrDefaultAsync();
            await printerService.LoadSlot(printer, slot, row.FilamentId!.Value, label);
        }
    }

    public async Task<Print> PatchPrint(long id, PatchPrintDto dto, long userId)
    {
        var print = await context.Prints
            .Include(p => p.FilamentUsage)
            .FirstOrDefaultAsync(p => p.Id == id)
            ?? throw new DoesNotExistException();

        // ---- Validate everything first: a rejected patch must leave the print untouched. ----
        // A print stays in its workspace: another printer must be in the same one.
        if (dto.PrinterId.HasValue
            && await PrinterWorkspaceAsync(dto.PrinterId.Value) is var targetWorkspaceId
            && (targetWorkspaceId == null || targetWorkspaceId != await PrinterWorkspaceAsync(print.PrinterId)))
        {
            throw new UserCannotAccessPrinterException();
        }
        var resultingPrinterId = dto.PrinterId ?? print.PrinterId;
        if (dto.ProjectId.HasValue && !await ProjectFitsPrinterAsync(userId, dto.ProjectId.Value, resultingPrinterId))
        {
            throw new DoesNotExistException();
        }
        if (dto.PrinterId.HasValue && !dto.ProjectId.HasValue && !dto.Clears("projectId")
            && print.ProjectId is { } keptProjectId
            && !await ProjectFitsPrinterAsync(userId, keptProjectId, resultingPrinterId))
        {
            throw new BadRequestException(
                "The print's project is in another workspace than that printer. Clear the project or pick one in the printer's workspace.");
        }

        // ---- Mutate. ----
        var slotsWithSpool = SlotsWithSpool(print);
        if (dto.FilamentUsage != null)
        {
            // First, because it is the one step that can still refuse (a foreign filament), and
            // it throws before touching the print.
            await ReplaceUsageRows(print, mapper.Map<List<PrintFilament>>(dto.FilamentUsage), userId);

            // The rows supersede the legacy scalar fields. The edit form shows a print's legacy
            // usage as one row and sends it back as a row, so keeping the scalars would count
            // that usage twice (totals add the scalar to the rows), and a row the user deleted
            // would reappear from them on reopen. This is what the full PUT always did, since the
            // form sends the scalars as null. Inventory is untouched: it is derived from rows
            // only, and a legacy scalar names no spool.
            print.FilamentType = null;
            print.FilamentUsageMg = null;
            print.EstimatedFilamentUsageMg = null;
        }

        if (dto.Title != null) { print.Title = dto.Title.Trim(); }
        if (dto.Status.HasValue) { print.Status = dto.Status.Value; }
        if (dto.PrinterId.HasValue) { print.PrinterId = dto.PrinterId.Value; }
        if (dto.ViewStatus.HasValue) { print.ViewStatus = dto.ViewStatus.Value; }
        if (dto.AllowComments.HasValue) { print.AllowComments = dto.AllowComments.Value; }
        if (dto.AllowFileDownloads.HasValue) { print.AllowFileDownloads = dto.AllowFileDownloads.Value; }

        if (dto.StartDate.HasValue) { print.StartDate = dto.StartDate; } else if (dto.Clears("startDate")) { print.StartDate = null; }
        if (dto.EstimatedPrintTimeInSeconds.HasValue) { print.EstimatedPrintTimeInSeconds = dto.EstimatedPrintTimeInSeconds; } else if (dto.Clears("estimatedPrintTimeInSeconds")) { print.EstimatedPrintTimeInSeconds = null; }
        if (dto.PrintTimeInSeconds.HasValue) { print.PrintTimeInSeconds = dto.PrintTimeInSeconds; } else if (dto.Clears("printTimeInSeconds")) { print.PrintTimeInSeconds = null; }
        if (dto.Notes != null) { print.Notes = dto.Notes; } else if (dto.Clears("notes")) { print.Notes = null; }
        if (dto.Url != null) { print.Url = dto.Url; } else if (dto.Clears("url")) { print.Url = null; }
        if (dto.FileName != null) { print.FileName = dto.FileName; } else if (dto.Clears("fileName")) { print.FileName = null; }
        if (dto.ProjectId.HasValue) { print.ProjectId = dto.ProjectId; } else if (dto.Clears("projectId")) { print.ProjectId = null; }

        if (dto.FilamentUsage != null)
        {
            await LoadPickedSpools(print, slotsWithSpool);
        }

        print.UpdatedById = userId;
        await context.SaveChangesAsync();

        telemetry.TrackEvent("PrintPatch");

        // Null-forgiven: the print was just saved, so the re-read always finds it.
        return (await GetPrintById(id))!;
    }

    public Task<Print> CompletePrint(long id, CompletePrintDto dto, long userId) =>
        CompletePrint(id, dto, userId, retryIfRaced: true);

    private async Task<Print> CompletePrint(long id, CompletePrintDto dto, long userId, bool retryIfRaced)
    {
        var print = await context.Prints
            .Include(p => p.FilamentUsage)
            .FirstOrDefaultAsync(p => p.Id == id)
            ?? throw new DoesNotExistException();

        var usage = dto.FilamentUsage ?? [];
        if (!await CanUseSpoolsOnPrinterAsync(userId, print.PrinterId, usage.Select(u => u.FilamentId).OfType<Guid>()))
        {
            throw new UserCannotAccessFilamentException();
        }

        await DetachSpoolsNotOwnedBy(print, userId);

        // The end time only fills a gap: a start date or duration already known wins over one
        // derived from it.
        var printTime = dto.PrintTimeInSeconds;
        if (dto.EndedAt is { } endedAt)
        {
            if (print.StartDate is { } start)
            {
                if (endedAt < start)
                {
                    throw new BadRequestException("endedAt is before the print's start date.");
                }
                var elapsed = (endedAt - start).TotalSeconds;
                if (printTime is null && elapsed > int.MaxValue)
                {
                    // The cast below would saturate rather than throw, storing a nonsense duration.
                    throw new BadRequestException("endedAt is too far after the print's start date.");
                }
                printTime ??= (int)elapsed;
            }
            else if (printTime.HasValue)
            {
                // Caught rather than pre-checked: AddSeconds range-checks the local clock time as
                // well as the UTC instant, so a negative offset near DateTimeOffset.MinValue
                // throws even when the UTC arithmetic fits (#198).
                try
                {
                    print.StartDate = endedAt.AddSeconds(-printTime.Value);
                }
                catch (ArgumentOutOfRangeException)
                {
                    throw new BadRequestException("endedAt is earlier than printTimeInSeconds allows.");
                }
            }
        }

        // Read before it is overwritten: only the move to a finished status notifies, so a retry
        // or an edit of a print that had already finished stays quiet (#166).
        var previousStatus = print.Status;
        print.Status = dto.Status;
        if (printTime.HasValue)
        {
            print.PrintTimeInSeconds = printTime;
        }

        // On a single-tool printer an unslotted row can only be slot 0's (#165).
        var singleTool = await context.Printers
            .Where(p => p.Id == print.PrinterId)
            .Select(p => p.SlotCount)
            .FirstOrDefaultAsync() == 1;
        MergeActualUsage(print, usage, singleTool, await UsageSpoolMeasures(usage, print));
        await UpdateFilamentUsageWeights(print);

        print.UpdatedById = userId;
        if (CompletePrintDto.IsFinished(previousStatus))
        {
            await context.SaveChangesAsync();
        }
        else if (!await PrintFinishTransition.SaveIfStillUnfinished(context, print, userId))
        {
            // An overlapping completion finished the print first (#199), and these tracked rows
            // predate its usage. Run again against what it stored, as a later retry would: a
            // replay of an already-finished print, which merges without adding a second row and
            // does not notify.
            context.ChangeTracker.Clear();
            if (retryIfRaced)
            {
                return await CompletePrint(id, dto, userId, retryIfRaced: false);
            }
            throw new DbUpdateConcurrencyException("The print changed while it was being completed.");
        }

        telemetry.TrackEvent("PrintComplete");

        await printFinishNotifier.NotifyIfJustFinished(print, previousStatus);

        // Null-forgiven: the print was just saved, so the re-read always finds it.
        return (await GetPrintById(id))!;
    }

    public Task<AddPrintResult> ClaimPrint(long id, ClaimPrintDto dto, long userId) =>
        ClaimPrint(id, dto, userId, retryIfRaced: true);

    private async Task<AddPrintResult> ClaimPrint(long id, ClaimPrintDto dto, long userId, bool retryIfRaced)
    {
        // ClaimPrintDto.Validate has already rejected a missing half; restated where flow analysis
        // can see it.
        if (dto.ExternalSource is not { } rawSource || dto.ExternalId is not { } rawExternalId)
        {
            throw new BadRequestException("externalSource and externalId are both required.");
        }

        var source = ExternalPrintIds.NormalizeSource(rawSource);
        var externalId = ExternalPrintIds.NormalizeId(rawExternalId);

        var print = await context.Prints
            .Where(p => p.Id == id)
            .Select(p => new { p.CreatedById, p.Status, p.ExternalSource, p.ExternalId, p.Printer.WorkspaceId })
            .FirstOrDefaultAsync()
            ?? throw new DoesNotExistException();

        // Claiming links a job to a print in the printer's workspace, which any member who may
        // log prints there may do (whoever started the print).
        if (!workspaceAccess.Can(await RolesAsync(userId), print.WorkspaceId, WorkspaceAction.CreatePrint))
        {
            throw new ForbiddenException();
        }

        // Checked before the status: a retried claim must still succeed after the print finished.
        // Case-insensitive, to agree with FindPrintIdByExternalPair's SQL (#204). See NormalizeId.
        if (string.Equals(print.ExternalSource, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(print.ExternalId, externalId, StringComparison.OrdinalIgnoreCase))
        {
            return await ClaimedResult(id, wasReplayed: true);
        }

        if (print.ExternalSource is not null || print.ExternalId is not null)
        {
            throw new PrintClaimConflictException("The print is already linked to another job.");
        }

        if (print.Status != PrintStatus.Printing)
        {
            throw new PrintClaimConflictException("Only a print that is Printing can be claimed.");
        }

        // The pair is unique per print creator (IX_Prints_User_ExternalSource_ExternalId), so it
        // is checked against the print's creator, not the caller.
        if (await FindPrintIdByExternalPair(print.CreatedById, source, externalId) is { } holder)
        {
            throw new PrintClaimConflictException("The job is already logged as another print.", holder);
        }

        Guid? connectionId = null;
        if (!string.IsNullOrWhiteSpace(dto.ConnectionInstanceId))
        {
            var instanceId = dto.ConnectionInstanceId.Trim();
            connectionId = await context.Connections
                .Where(c => c.UserId == userId && c.InstanceId == instanceId)
                .Select(c => (Guid?)c.Id)
                .FirstOrDefaultAsync();
        }

        // One conditional UPDATE, so two claims of the same print cannot both pass the checks
        // above and the later one silently overwrite the earlier one's pair: whichever runs
        // second matches no row. IX_Prints_User_ExternalSource_ExternalId rejects it instead when a
        // create for the same job committed in between.
        var startDate = dto.StartDate;
        var fileHash = PrintFileHashes.Parse(dto.FileHash);
        var now = DateTime.UtcNow;
        int updated;
        try
        {
            updated = await context.Prints
                .Where(p => p.Id == id
                    && p.Status == PrintStatus.Printing
                    && p.ExternalSource == null
                    && p.ExternalId == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ExternalSource, source)
                    .SetProperty(p => p.ExternalId, externalId)
                    .SetProperty(p => p.ConnectionId, p => connectionId ?? p.ConnectionId)
                    .SetProperty(p => p.StartDate, p => p.StartDate ?? startDate)
                    .SetProperty(p => p.FileHash, p => p.FileHash ?? fileHash)
                    .SetProperty(p => p.UpdatedById, userId)
                    // ExecuteUpdate bypasses the context's SaveChanges timestamping.
                    .SetProperty(p => p.UpdatedDate, now));
        }
        catch (System.Data.Common.DbException ex)
        {
            if (await FindPrintIdByExternalPair(print.CreatedById, source, externalId) is { } winner && winner != id)
            {
                throw new PrintClaimConflictException("The job is already logged as another print.", winner, ex);
            }
            throw;
        }

        if (updated == 0)
        {
            // Lost to a concurrent claim or status change. Retry once against what is there now:
            // the same pair replays, anything else is the conflict it would have been.
            if (retryIfRaced)
            {
                return await ClaimPrint(id, dto, userId, retryIfRaced: false);
            }
            throw new PrintClaimConflictException("The print changed while it was being claimed.");
        }

        cacheVersionService.InvalidateResourceCaches(userId, print.WorkspaceId);
        telemetry.TrackEvent("PrintClaimed");

        return await ClaimedResult(id, wasReplayed: false);
    }

    private async Task<long?> FindPrintIdByExternalPair(long userId, string source, string externalId) =>
        await context.Prints
            .Where(p => p.CreatedById == userId && p.ExternalSource == source && p.ExternalId == externalId)
            .Select(p => (long?)p.Id)
            .FirstOrDefaultAsync();

    private async Task<AddPrintResult> ClaimedResult(long id, bool wasReplayed) =>
        // Null-forgiven: the print was read a moment ago and a claim never deletes it.
        new((await GetPrintById(id))!, wasReplayed);

    public async Task<List<ClaimablePrintDto>> GetClaimablePrints(
        long workspaceId, long printerId, DateTimeOffset? createdAfter, int limit, CancellationToken ct)
    {
        // Any member's Printing print on that printer, in the active workspace: whoever started
        // it, the connector watching the printer is the one that knows the job.
        var query = context.Prints
            .InWorkspace(workspaceId)
            .Where(p => p.PrinterId == printerId
                && p.Status == PrintStatus.Printing
                // A print MCP create_print made carries its idempotency key as the pair, so it is
                // excluded too: claiming it would break that key's replay.
                && p.ExternalSource == null
                && p.ExternalId == null);

        if (createdAfter is { } after)
        {
            var afterUtc = after.UtcDateTime;
            query = query.Where(p => p.CreatedDate > afterUtc);
        }

        var prints = await query
            .OrderByDescending(p => p.CreatedDate)
            .ThenByDescending(p => p.Id)
            .Take(limit)
            .Include(p => p.FilamentUsage!)
                .ThenInclude(pf => pf.Filament)
            .AsSplitQuery()
            .AsNoTracking()
            .ToListAsync(ct);

        return prints.Select(p => new ClaimablePrintDto
        {
            Id = p.Id,
            Title = p.Title,
            PrinterId = p.PrinterId,
            Status = p.Status,
            Source = p.Source,
            FileName = p.FileName,
            FileHash = p.FileHash is { } hash ? Convert.ToHexStringLower(hash) : null,
            CreatedDate = DateTime.SpecifyKind(p.CreatedDate, DateTimeKind.Utc),
            StartDate = p.StartDate,
            // Slicer is set exactly when settings were recorded with the print: today through a
            // CuraSetting (ApplyProvenance), and by #164 for connector-sent settings.
            HasSlicerSettings = p.Slicer != null,
            FilamentUsage = mapper.Map<List<PrintFilamentSummaryDto>>(p.FilamentUsage!.OrderBy(f => f.Slot ?? int.MaxValue)),
        }).ToList();
    }

    /// <summary>
    /// Writes actual usage onto the print's rows. A measurement that names a row of the print
    /// (<see cref="CompletePrintFilamentUsageDto.RowId"/>) fills that row, which keeps a spool
    /// already linked to it; the others are matched by filament first. A row with a
    /// filament that no row has yet takes the print's unlinked row for its slot when it names one,
    /// and links that row to the filament (#162): a spool loaded after the print started then
    /// completes the row its estimate is on instead of adding a second row for the same tool. A
    /// row with no filament is matched to the print's unlinked row for its slot when it names one,
    /// otherwise in order against the remaining unlinked rows, so a retried completion updates the
    /// row the first one added instead of adding another. Each unlinked row is claimed at most
    /// once, with slot-only rows claiming theirs before rows with a filament. A match keeps its
    /// estimate and notes; an incoming row with no match is added. Rows the completion does not
    /// mention are untouched.
    /// <para>
    /// On a <paramref name="singleTool"/> printer an unlinked row with no slot counts as slot 0's
    /// in both slot passes, and is stamped slot 0 when one takes it (#165): the Slic3r uploader
    /// writes its estimate with no slot, and a connector completes the same tool as slot 0. On a
    /// multi-tool printer an unslotted row is ambiguous, so it is left to the in-order match.
    /// </para>
    /// </summary>
    private void MergeActualUsage(
        Print print,
        IEnumerable<CompletePrintFilamentUsageDto> usage,
        bool singleTool,
        IReadOnlyDictionary<Guid, SpoolMeasure> spools)
    {
        var rows = print.FilamentUsage!;
        var unlinked = rows.Where(r => r.FilamentId is null).OrderBy(r => r.Id).ToList();

        PrintFilament? TakeUnlinkedRowOnSlot(int? slot)
        {
            // A row stamped with the slot wins over an unslotted one.
            var row = unlinked.FirstOrDefault(r => r.Slot == slot)
                ?? (singleTool && slot == 0 ? unlinked.FirstOrDefault(r => r.Slot is null) : null);
            if (row != null)
            {
                unlinked.Remove(row);
                if (singleTool)
                {
                    row.Slot ??= 0;
                }
            }
            return row;
        }

        // A row named by id first (printlog-bridge#128), so no other pass can take it. It keeps a
        // spool the user linked; an id that isn't on the print leaves the measurement to the
        // passes below.
        var incomingRows = usage.ToList();
        var named = new Dictionary<CompletePrintFilamentUsageDto, PrintFilament>();
        foreach (var incoming in incomingRows.Where(u => u.RowId is not null))
        {
            var row = rows.FirstOrDefault(r => r.Id == incoming.RowId);
            if (row == null || named.ContainsValue(row))
            {
                continue;
            }
            named[incoming] = row;
            unlinked.Remove(row);
            row.FilamentId ??= incoming.FilamentId;
            row.Slot ??= incoming.Slot;
        }
        var unnamed = incomingRows.Where(u => !named.ContainsKey(u)).ToList();

        // Slots next, so an in-order match below cannot take a row a later slot names.
        var matches = new Dictionary<CompletePrintFilamentUsageDto, PrintFilament?>();
        // A slot's measurement with no spool takes that slot's row with no spool, else its row
        // whose spool no other measurement names: one linked since the print started (loading
        // the spool fills it, printlog-bridge#128), which a retry also finds again.
        var namedSpools = incomingRows.Select(u => u.FilamentId).OfType<Guid>().ToHashSet();
        var claimed = new HashSet<PrintFilament>(named.Values);
        foreach (var incoming in unnamed.Where(u => u.FilamentId is null && u.Slot is not null))
        {
            var row = TakeUnlinkedRowOnSlot(incoming.Slot)
                ?? rows.FirstOrDefault(r => r.Slot == incoming.Slot
                    && r.FilamentId is { } linked && !namedSpools.Contains(linked)
                    && !claimed.Contains(r));
            if (row != null)
            {
                claimed.Add(row);
            }
            matches[incoming] = row;
        }

        // Then a filament no row has yet, on a slot: it takes what the slot-only rows left of that
        // slot's unlinked row. Claimed here rather than in the loop below for the same reason.
        foreach (var incoming in unnamed.Where(u => u.FilamentId is not null && u.Slot is not null))
        {
            if (rows.Any(r => r.FilamentId == incoming.FilamentId))
            {
                continue;
            }
            matches[incoming] = TakeUnlinkedRowOnSlot(incoming.Slot);
        }

        foreach (var incoming in incomingRows)
        {
            PrintFilament? row;
            if (named.TryGetValue(incoming, out var namedRow))
            {
                row = namedRow;
            }
            else if (incoming.FilamentId is { } filamentId)
            {
                row = rows.FirstOrDefault(r => r.FilamentId == filamentId && !named.ContainsValue(r))
                    ?? matches.GetValueOrDefault(incoming);
                // Linked before UpdateFilamentUsageWeights runs, so the row's weight is derived
                // from this filament and counts against its remaining amount.
                if (row != null)
                {
                    row.FilamentId = filamentId;
                }
            }
            else if (incoming.Slot is not null)
            {
                row = matches[incoming];
            }
            else
            {
                row = unlinked.FirstOrDefault();
                if (row != null)
                {
                    unlinked.Remove(row);
                }
            }

            if (row == null)
            {
                row = new PrintFilament
                {
                    Id = Guid.NewGuid(),
                    PrintId = print.Id,
                    FilamentId = incoming.FilamentId,
                    Slot = incoming.Slot,
                    EstimatedSource = PrintFilament.SourceMeasurement.Weight,
                };
                // Added explicitly, for the same reason as in ReplaceUsageRows.
                context.PrintFilament.Add(row);
                rows.Add(row);
            }

            // Validation guarantees a source. All three values are replaced so a figure from an
            // earlier completion cannot outlive the measurement that produced it. The spool's own
            // measurement decides between several the row carries (printlog-bridge#97).
            var spool = row.FilamentId is { } linkedId ? spools.GetValueOrDefault(linkedId) : null;
            row.Source = incoming.ResolveSourceFor(spool?.Source, spool?.HasDiameter ?? false)!.Value;
            row.AmountMg = incoming.AmountMg;
            row.LengthInM = incoming.LengthInM;
            row.VolumeMl = incoming.VolumeMl;
            // Replaced with the values, and measured unless the connector says otherwise, so an
            // older bridge's completion stays a measurement (printlog-bridge#82).
            row.ActualIsEstimate = incoming.ActualIsEstimate ?? false;
        }
    }

    /// <summary>How a spool is measured, and whether it has a diameter to convert a length with.</summary>
    private sealed record SpoolMeasure(PrintFilament.SourceMeasurement Source, bool HasDiameter);

    /// <summary>
    /// How each spool a completion names is measured, for
    /// <see cref="CompletePrintFilamentUsageDto.ResolveSourceFor"/>. A spool missing here falls
    /// back to the row's own source.
    /// </summary>
    private async Task<Dictionary<Guid, SpoolMeasure>> UsageSpoolMeasures(
        IEnumerable<CompletePrintFilamentUsageDto> usage, Print print)
    {
        // The print's own spools too: a row named by rowId, or found by its slot, keeps the
        // spool linked to it when the completion sends none.
        var ids = usage.Select(u => u.FilamentId)
            .Concat((print.FilamentUsage ?? []).Select(r => r.FilamentId))
            .OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var spools = await context.Filaments
            .Where(f => ids.Contains(f.Id))
            .Select(f => new
            {
                f.Id,
                f.Source,
                HasDiameter = f.MaterialCategory.HasDiameter && f.DiameterMm > 0,
            })
            .ToListAsync();
        // The two enums share their values: Weight 1, Length 2, Volume 3.
        return spools.ToDictionary(f => f.Id, f => new SpoolMeasure((PrintFilament.SourceMeasurement)(int)f.Source, f.HasDiameter));
    }

    /// <summary>
    /// When we save the filament usage, we need to ensure that the filament weights, lengths and volume are correctly filled out.
    /// </summary>
    public async Task UpdateFilamentUsageWeights(Print print)
    {
        // OfType unwraps first so the != default test below compares a plain Guid and needs no
        // .Value. The empty-GUID exclusion is kept deliberately: it is belt-and-braces with the
        // identical guard at the top of the loop below, and dropping it here would make this
        // list depend on that one staying put.
        var filamentIds = print.FilamentUsage!
            .Select(pf => pf.FilamentId)
            .OfType<Guid>()
            .Where(id => id != default)
            .Distinct()
            .ToList();

        if (filamentIds.Count == 0) return;

        var filamentMap = await context.Filaments
            .Where(f => filamentIds.Contains(f.Id))
            .Include(f => f.MaterialCategory)
            .AsNoTracking()
            .ToDictionaryAsync(f => f.Id);

        foreach (var pf in print.FilamentUsage!)
        {
            if (!pf.FilamentId.HasValue || pf.FilamentId == default(Guid))
            {
                continue;
            }

            if (!filamentMap.TryGetValue(pf.FilamentId.Value, out var filament))
            {
                continue;
            }

            DeriveUsageMeasurements(pf, filament);
        }
    }



    public async Task<Print> UpdatePrintStatus(long id, PrintStatus newStatus, long userId)
    {
        var existingPrint = await GetPrintById(id);

        if (existingPrint == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        // Set the new status
        existingPrint.Status = newStatus;
        existingPrint.UpdatedById = userId;

        context.Entry(existingPrint).State = EntityState.Modified;

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!PrintExists(id))
            {
                throw new DoesNotExistException();
            }
            else
            {
                throw;
            }
        }

        telemetry.TrackEvent("PrintStatusEdit");

        return existingPrint;
    }

    public async Task SetDefaultImage(long printId, int newDefaultImageId)
    {
        if (!await context.Prints.AnyAsync(p => p.Id == printId))
        {
            throw new ArgumentNullException(nameof(printId));
        }

        var selectedImage = await context.PrintImages.FindAsync(newDefaultImageId);
        // Null-forgiven: an unknown image id already threw here. Note the print existence
        // check above throws ArgumentNullException but the image is not validated — tracked
        // in #57 rather than changed in this annotation-only pass.
        selectedImage!.IsDefault = true;

        // Set other defaults to false;
        var otherEntities = await context.PrintImages.Where(p => p.PrintId == printId && p.IsDefault == true && p.Id != newDefaultImageId).ToListAsync();
        otherEntities.ForEach(p => p.IsDefault = false);

        await context.SaveChangesAsync();
    }

    public async Task<BulkPrintOperationResult> BulkDeletePrints(long userId, IReadOnlyList<long> printIds, CancellationToken ct)
    {
        if (printIds.Count == 0)
        {
            throw new BulkRequestInvalidException("printIds must contain at least one id.");
        }
        if (printIds.Count > MaxBulkPrintIds)
        {
            throw new BulkRequestInvalidException($"printIds must contain at most {MaxBulkPrintIds} ids.");
        }
        if (printIds.Count != printIds.Distinct().Count())
        {
            throw new BulkRequestInvalidException("printIds must not contain duplicates.");
        }

        // The delete cascade dereferences Comments, Images and FilamentUsage with the
        // null-forgiving operator and lazy loading is off, so the graph must be loaded here.
        // This mirrors GetPrintById.
        var prints = await context.Prints
            .Include(p => p.Printer)
            .Include(p => p.Images!)
                .ThenInclude(i => i.File)
            .Include(p => p.Comments!)
                .ThenInclude(c => c.Comment)
            .Include(p => p.FilamentUsage!)
            .Where(p => printIds.Contains(p.Id))
            .AsSplitQuery()
            .ToListAsync(ct);

        var byId = prints.ToDictionary(p => p.Id);
        var result = new BulkPrintResultDto();
        var affectedUserIds = new HashSet<long> { userId };
        var affectedWorkspaceIds = new HashSet<long>();
        var toDelete = new List<Print>();
        var roles = await RolesAsync(userId, ct);

        foreach (var printId in printIds)
        {
            if (!byId.TryGetValue(printId, out var print))
            {
                // Already gone is the goal state, not a failure.
                result.Succeeded.Add(printId);
                continue;
            }

            // Parity with the single-item DeletePrint: the same rule as editing.
            if (!CanEditPrint(roles, print.Printer.WorkspaceId, print.CreatedById))
            {
                result.Failed.Add(new BulkPrintFailureDto { Id = printId, Reason = "Forbidden" });
                continue;
            }

            affectedUserIds.Add(print.CreatedById);
            affectedUserIds.Add(print.Printer.UserId);
            if (print.Printer.WorkspaceId is { } workspaceId)
            {
                affectedWorkspaceIds.Add(workspaceId);
            }
            toDelete.Add(print);
            result.Succeeded.Add(printId);
        }

        if (toDelete.Count > 0)
        {
            await RemovePrintGraph(toDelete, ct);
            await context.SaveChangesAsync(ct);
        }

        return new BulkPrintOperationResult(
            result,
            affectedUserIds,
            toDelete.Select(p => new DeletedPrintInfo(p.Id, p.CreatedDate)).ToList(),
            affectedWorkspaceIds);
    }

    /// <summary>
    /// Queues one or more fully-loaded prints and everything hanging off them for removal.
    /// Does not save - the caller decides the transaction boundary. The prints must have been
    /// loaded with their Comments, Images and FilamentUsage, which this dereferences.
    /// </summary>
    private async Task RemovePrintGraph(IReadOnlyList<Print> prints, CancellationToken ct)
    {
        var printIds = prints.Select(p => p.Id).ToList();

        foreach (var print in prints)
        {
            // Remove Print Comments.
            foreach (var comment in print.Comments!.ToArray())
            {
                context.Comments.Remove(comment.Comment);
            }
            context.PrintComments.RemoveRange(print.Comments!.ToArray());

            // Remove Print Images.
            foreach (var image in print.Images!.ToArray())
            {
                context.Files.Remove(image.File);
            }
            context.PrintImages.RemoveRange(print.Images!.ToArray());

            // Remove PrintFilament for this print.
            context.PrintFilament.RemoveRange(print.FilamentUsage!.ToArray());
        }

        // The derivative File rows (thumbnail, social) are not loaded with the images, and their
        // FKs are Restrict, so read them by id. Like the originals above, their blobs stay.
        var derivativeFileIds = prints
            .SelectMany(p => p.Images!)
            .SelectMany(i => new[] { i.ThumbnailFileId, i.SocialFileId })
            .OfType<Guid>()
            .ToList();
        if (derivativeFileIds.Count > 0)
        {
            var derivativeFiles = await context.Files
                .Where(f => derivativeFileIds.Contains(f.Id))
                .ToListAsync(ct);
            context.Files.RemoveRange(derivativeFiles);
        }

        // Remove Print Attachments.
        var attachments = await context.PrintAttachments
            .Include(a => a.File)
            .Where(a => printIds.Contains(a.PrintId))
            .ToListAsync(ct);
        foreach (var attachment in attachments)
        {
            context.Files.Remove(attachment.File);
        }
        context.PrintAttachments.RemoveRange(attachments);

        // Remove Notifications referencing these prints.
        var notifications = await context.Notifications
            .Where(n => n.PrintId.HasValue && printIds.Contains(n.PrintId.Value))
            .ToListAsync(ct);
        context.Notifications.RemoveRange(notifications);

        context.Prints.RemoveRange(prints);
    }

    /// <summary>
    /// Deletes one print and everything hanging off it. Shares <see cref="RemovePrintGraph"/>
    /// with the bulk path so the two cannot drift apart on what a delete cascades to.
    /// </summary>
    public async Task DeletePrint(Print print)
    {
        if (print == null)
        {
            throw new ArgumentNullException(nameof(print));
        }

        await RemovePrintGraph([print], CancellationToken.None);
        await context.SaveChangesAsync();
    }


    /// <summary>
    /// Adds a comment to a print
    /// </summary>
    /// <param name="print"></param>
    /// <param name="commentBody"></param>
    /// <param name="userId"></param>
    /// <returns></returns>
    public async Task<Comment> AddPrintComment(Print print, string commentBody, long userId)
    {
        // Before anything is written, so a refused comment leaves no row and notifies no one.
        await EnsureCommentWithinLimits(print, userId);

        var comment = new Comment()
        {
            Body = commentBody.Trim(),
            CreatedById = userId,
            UpdatedById = userId,
        };
        context.Comments.Add(comment);

        var printComment = new PrintComment()
        {
            Print = print,
            Comment = comment,
            CreatedById = userId,
            UpdatedById = userId,
        };
        context.PrintComments.Add(printComment);

        await context.SaveChangesAsync();

        telemetry.TrackEvent("CommentAdded");

        // Get commenter info for notifications
        var commenter = await context.Users.FindAsync(userId);
        var commenterDisplayName = commenter?.DisplayName ?? "Someone";

        // Build recipient list: print owner (if not the commenter) + previous unique commenters
        var previousCommenterIds = await context.PrintComments
            .Where(pc => pc.PrintId == print.Id && pc.CommentId != comment.Id)
            .Select(pc => pc.Comment.CreatedById)
            .Distinct()
            .Where(id => id != userId && id != print.CreatedById)
            .ToListAsync();

        var recipients = new List<(long RecipientUserId, bool IsRecipientPrintOwner)>();
        if (print.CreatedById != userId)
            recipients.Add((print.CreatedById, true));
        recipients.AddRange(previousCommenterIds.Select(id => (id, false)));

        await notificationService.CreateCommentNotifications(
            recipients,
            print.Id,
            print.Title,
            comment.Id,
            userId,
            commenterDisplayName);

        return comment;
    }

    /// <summary>
    /// Throws <see cref="CommentLimitExceededException"/> when <paramref name="userId"/> may not
    /// comment on <paramref name="print"/> now (<see cref="CommentLimits"/>). Counted from the
    /// comments' CreatedDate, which SaveChanges stamps with DateTime.UtcNow, so this reads the
    /// same clock.
    /// </summary>
    private async Task EnsureCommentWithinLimits(Print print, long userId)
    {
        var total = await context.PrintComments.CountAsync(pc => pc.PrintId == print.Id);
        if (total >= CommentLimits.MaxCommentsPerPrint)
        {
            throw new CommentLimitExceededException(
                $"This print has reached the limit of {CommentLimits.MaxCommentsPerPrint.ToString("N0", CultureInfo.InvariantCulture)} comments.");
        }

        // The owner replies to people on their own print; only the total applies to them.
        if (print.CreatedById == userId)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var since = now - CommentLimits.DayWindow;
        var recent = await context.PrintComments
            .Where(pc => pc.PrintId == print.Id && pc.Comment.CreatedById == userId && pc.Comment.CreatedDate >= since)
            .Select(pc => pc.Comment.CreatedDate)
            .ToListAsync();
        recent.Sort();

        var retryAfter = RetryAfter(recent, now, CommentLimits.ShortWindow, CommentLimits.PerCommenterShortWindowMax)
                         ?? RetryAfter(recent, now, CommentLimits.DayWindow, CommentLimits.PerCommenterDayMax);
        if (retryAfter is { } wait)
        {
            throw new CommentLimitExceededException(
                "You are commenting on this print too often. Try again later.", wait);
        }

        // How long until one more comment fits in the window, or null if it fits now. With
        // `count` comments in the window and room for `max`, the (count - max + 1)th oldest has
        // to age out first. `created` is sorted, oldest first.
        static TimeSpan? RetryAfter(List<DateTime> created, DateTime now, TimeSpan window, int max)
        {
            var inWindow = created.Where(d => d >= now - window).ToList();
            if (inWindow.Count < max)
            {
                return null;
            }

            var wait = inWindow[inWindow.Count - max] + window - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);
        }
    }

    private bool PrintExists(long id)
    {
        return context.Prints.Any(e => e.Id == id);
    }

    private enum FeedItemType { Print, Project }

    private sealed class FeedSortItem
    {
        public FeedItemType Type { get; init; }
        public long? PrintId { get; init; }
        public Guid? ProjectId { get; init; }
        public DateTimeOffset SortDate { get; init; }
        public string? SortTitle { get; init; }
        public long TotalFilamentWeightMg { get; init; }
    }

    public async Task<List<PrintFeedSummaryDto>> GetPrintFeedSummary(long? currentUserId, int numberOfRecords, DateTimeOffset fromDateTime)
    {
        // TODO: Use the currentUserId to filter the feed based on friends, likes, etcetc

        var prints = await context.Prints
            .Where(p => p.CreatedDate < fromDateTime)
            .Where(p => p.ViewStatus == PrintViewStatus.Public) // Only show public prints
            .OrderByDescending(p => p.CreatedDate)
            .Take(numberOfRecords)
            .ProjectTo<PrintFeedSummaryDto>(mapper.ConfigurationProvider)
            .AsNoTracking()
            .ToListAsync();

        return prints;
    }

    public async Task<PagedList<GroupedFeedItemDto>> GetGroupedFeedAsync(
        int pageNumber,
        int pageSize,
        long workspaceId,
        string? searchText = null,
        IEnumerable<long>? filterByPrinterIds = null,
        IEnumerable<Guid>? filterByFilamentIds = null,
        Print.PrintStatus? filterByStatus = null,
        SortRequest<PrintSummarySortColumn>? sortRequest = null)
    {
        var query = new GroupedFeedQuery(
            workspaceId, searchText, filterByPrinterIds?.ToList(), filterByFilamentIds?.ToList(), filterByStatus,
            sortRequest?.SortColumn, sortRequest?.SortDirection);
        var order = await LoadGroupedFeedOrderAsync(context, query, CancellationToken.None);
        return await GetGroupedFeedPageAsync(order, pageNumber, pageSize);
    }

    /// <summary>
    /// Phases 1 to 4 of the grouped feed: which rows match, and in what order. This is the part
    /// whose cost grows with the user's prints (every standalone print's sort key, every project's
    /// start dates, the usage rows of all of them), so the controller caches its result on the
    /// user's cache version and every page of one query is served from that one entry (#309).
    ///
    /// <para>Static, and handed its context, because it runs inside a
    /// <see cref="Caching.CachedComputation"/> scope: see that type for why a shared computation
    /// must not use the request's <see cref="PrintLogContext"/>. Everything it reads is changed
    /// only by writes that already bump the version (prints, their usage rows, projects, and the
    /// spools whose density and diameter resolve a usage row), as the summaries require.</para>
    /// </summary>
    internal static async Task<GroupedFeedOrder> LoadGroupedFeedOrderAsync(
        PrintLogContext context, GroupedFeedQuery query, CancellationToken ct)
    {
        var workspaceId = query.WorkspaceId;
        var searchText = query.SearchText;
        var filterByStatus = query.Status;
        var printerIdList = query.PrinterIds;
        var filamentIdList = query.FilamentIds;

        bool hasFilters = !string.IsNullOrWhiteSpace(searchText)
            || filterByStatus.HasValue
            || (printerIdList != null && printerIdList.Any())
            || (filamentIdList != null && filamentIdList.Any());

        // ── Phase 1: Build the filtered print queries ─────────────────────────────
        // The non-text filters are shared by both branches; the text search is not, because a
        // print with no project cannot match on a project's name. Build the shared part first.
        IQueryable<Print> baseQuery = context.Prints
            .InWorkspace(workspaceId);

        if (filterByStatus.HasValue)
            baseQuery = baseQuery.Where(p => p.Status == filterByStatus.Value);

        if (printerIdList != null && printerIdList.Any())
            baseQuery = baseQuery.Where(p => printerIdList.Contains(p.PrinterId));

        if (filamentIdList != null && filamentIdList.Any())
        {
            baseQuery = baseQuery.Where(p =>
                p.FilamentUsage!.Any(pf => pf.FilamentId.HasValue && filamentIdList.Contains((Guid)pf.FilamentId)));
        }

        var criterias = PrintSearchPredicate.SplitCriteria(searchText);

        // Project-assigned prints: the project's name is on the row the user sees, so it is
        // searchable and the join to Projects earns its place.
        IQueryable<Print> filteredPrintQuery = baseQuery;
        foreach (var text in criterias)
            filteredPrintQuery = filteredPrintQuery.Where(PrintSearchPredicate.TitleNotesOrProjectName(text));

        // Standalone prints: ProjectId IS NULL, so the LEFT JOIN the project-name term generates
        // can only ever produce NULL and `Project.Name LIKE …` is never true. Carrying that term
        // here made every standalone-branch query join Projects and evaluate a third LIKE — over
        // a nvarchar(max) column — to reach a result it could not change.
        IQueryable<Print> standalonePrintQuery = baseQuery.Where(p => p.ProjectId == null);
        foreach (var text in criterias)
            standalonePrintQuery = standalonePrintQuery.Where(PrintSearchPredicate.TitleOrNotes(text));

        // ── Phase 2: Determine filtered print counts per project (only needed when filters are active) ──
        Dictionary<Guid, int> filteredGroupLookup;
        if (hasFilters)
        {
            var groups = await filteredPrintQuery
                .Where(p => p.ProjectId != null)
                .GroupBy(p => p.ProjectId)
                .Select(g => new { ProjectId = g.Key, FilteredPrintCount = g.Count() })
                .ToListAsync(ct);
            filteredGroupLookup = groups
                // Non-null by the Where; the group is still needed for the value selector, so
                // a Select+OfType unwrap here would discard FilteredPrintCount.
                .Where(g => g.ProjectId.HasValue)
                .ToDictionary(g => g.ProjectId!.Value, g => g.FilteredPrintCount);
        }
        else
        {
            filteredGroupLookup = new Dictionary<Guid, int>();
        }

        // ── Phase 3: Lightweight sort-key queries (no navigation loads) ───────────
        // Projects: two queries joined in memory to avoid a correlated subquery per row.
        // Intentionally sums ALL project prints (not just filtered) so sort order reflects overall project weight.
        var projectList = await context.Projects
            .InWorkspace(workspaceId)
            .Select(p => new { p.Id, p.CreatedDate, p.Name, p.StartDateOverride })
            .AsNoTracking()
            .ToListAsync(ct);

        // Each row resolved by FilamentProfile.UsageRowMg and rounded once in SQL, then summed
        // per project, exactly as the project pages total them.
        // The resin in mL (#294) rides along: each row by FilamentProfile.UsageRowMl, as the
        // project pages total it.
        //
        // The rows are summed here, not with a SQL GROUP BY: a resolved row reads its spool
        // through a navigation, and grouping over that made EF write each SUM as a subquery
        // that runs again for every group.
        var projectUsageRows = await context.PrintFilament
            .Where(pf => pf.Print.Printer.WorkspaceId == workspaceId && pf.Print.ProjectId != null)
            .Select(ExpressionSplice.With((PrintFilament pf, double mg, double ml) => new { pf.Print.ProjectId, Mg = (long)Math.Round(mg), Ml = ml },
                FilamentProfile.UsageRowMg, FilamentProfile.UsageRowMl))
            .AsNoTracking()
            .ToListAsync(ct);

        var projectFilamentTotals = projectUsageRows
            .GroupBy(x => x.ProjectId)
            .Select(g => new { ProjectId = g.Key, Mg = g.Sum(x => x.Mg), Ml = g.Sum(x => x.Ml) })
            .ToList();

        var projectFilamentLookup = projectFilamentTotals
            // Non-null by the Where; the row is still needed for the value selector.
            .Where(x => x.ProjectId.HasValue)
            .ToDictionary(x => x.ProjectId!.Value, x => x.Mg);

        var projectVolumeLookup = projectFilamentTotals
            .Where(x => x.ProjectId.HasValue)
            .ToDictionary(x => x.ProjectId!.Value, x => PrintMetrics.RoundMl(x.Ml));

        // Start only: the feed carries no finish date, so there is no reason to load the
        // duration columns or compute a finish here.
        //
        // The MIN is folded in memory rather than pushed into SQL. Print.StartDate is a
        // DateTimeOffset?, and the SQLite provider the test suite runs on stores that as text
        // INCLUDING the offset suffix and compares it lexicographically — so across rows with
        // mixed offsets a SQL MIN can pick a different row on SQLite than on SQL Server.
        // Two small columns per project-assigned print is the price of not having CI and
        // production disagree about a sort key.
        var projectStartRows = await context.Prints
            .Where(p => p.Printer.WorkspaceId == workspaceId && p.ProjectId != null && p.StartDate != null)
            .Select(p => new { p.ProjectId, p.StartDate })
            .AsNoTracking()
            .ToListAsync(ct);

        var projectStartLookup = projectStartRows
            .Where(x => x.ProjectId.HasValue)
            .GroupBy(x => x.ProjectId!.Value)
            .ToDictionary(g => g.Key, g => g.Min(x => x.StartDate));

        var projectSortKeys = projectList.Select(p => new FeedSortItem
        {
            Type = FeedItemType.Project,
            ProjectId = p.Id,
            // Was the project's CreatedDate, which is why a project whose prints all ran in
            // March sorted as though it happened the day the row was created.
            SortDate = ProjectDateResolver.ResolveStartInstant(
                p.StartDateOverride,
                projectStartLookup.TryGetValue(p.Id, out var earliest) ? earliest : null,
                p.CreatedDate),
            SortTitle = p.Name,
            TotalFilamentWeightMg = projectFilamentLookup.TryGetValue(p.Id, out var pw) ? pw : 0L
        }).ToList();

        // Standalone prints: same split to avoid correlated subquery per row.
        var standalonePrintList = await standalonePrintQuery
            .Select(p => new { p.Id, p.StartDate, p.CreatedDate, p.Title })
            .AsNoTracking()
            .ToListAsync(ct);

        // Joining PrintFilament back to the filtered query would re-run the text search — the
        // most expensive predicate in the request, a scan of the user's prints with a LOB read
        // per row for Notes — a second time to reach the same set of ids. The ids are already
        // materialized above, and IX_PrintFilament_PrintId includes every measure, so seeking
        // on them covers the usage rows. Since #229 each row also joins its spool for density
        // and diameter, so a row recorded only as a length or volume counts.
        //
        // Only the material sort reads these totals, so no other sort loads them. The rows are
        // summed here for the same reason as the project totals above: as a SQL GROUP BY this was
        // one subquery per print, each parsing the whole id list again, which took seconds for a
        // user with thousands of prints.
        var standaloneFilamentLookup = new Dictionary<long, long>();
        if (query.SortColumn == PrintSummarySortColumn.FilamentUsage && standalonePrintList.Count > 0)
        {
            var standalonePrintIds = standalonePrintList.Select(p => p.Id).ToList();
            var standaloneUsageRows = await context.PrintFilament
                .Where(pf => standalonePrintIds.Contains(pf.PrintId))
                .Select(ExpressionSplice.With((PrintFilament pf, double mg) => new { pf.PrintId, Mg = (long)Math.Round(mg) }, FilamentProfile.UsageRowMg))
                .AsNoTracking()
                .ToListAsync(ct);

            standaloneFilamentLookup = standaloneUsageRows
                .GroupBy(x => x.PrintId)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Mg));
        }

        var standaloneSortKeys = standalonePrintList.Select(p => new FeedSortItem
        {
            Type = FeedItemType.Print,
            PrintId = p.Id,
            SortDate = p.StartDate
                ?? new DateTimeOffset(DateTime.SpecifyKind(p.CreatedDate, DateTimeKind.Utc)),
            SortTitle = p.Title,
            TotalFilamentWeightMg = standaloneFilamentLookup.TryGetValue(p.Id, out var spw) ? spw : 0L
        }).ToList();

        // ── Phase 4: Merge, sort, paginate the lightweight keys ───────────────────
        IEnumerable<FeedSortItem> merged = projectSortKeys.Concat(standaloneSortKeys);

        if (query.SortColumn == PrintSummarySortColumn.Title)
        {
            merged = query.SortDirection == SortDirection.Asc
                ? merged.OrderBy(x => x.SortTitle)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0)
                : merged.OrderByDescending(x => x.SortTitle)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0);
        }
        else if (query.SortColumn == PrintSummarySortColumn.FilamentUsage)
        {
            merged = query.SortDirection == SortDirection.Asc
                ? merged.OrderBy(x => x.TotalFilamentWeightMg)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0)
                : merged.OrderByDescending(x => x.TotalFilamentWeightMg)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0);
        }
        else
        {
            bool asc = query.SortDirection == SortDirection.Asc;
            // Ties are now the COMMON case: a date-only override sorts every pinned project to
            // the same UTC midnight. Without a deterministic tie-breaker equal keys can reorder
            // between page requests, duplicating a row on one page and dropping it from the next.
            merged = asc
                ? merged.OrderBy(x => x.SortDate)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0)
                : merged.OrderByDescending(x => x.SortDate)
                        .ThenBy(x => x.Type)
                        .ThenBy(x => x.ProjectId ?? Guid.Empty)
                        .ThenBy(x => x.PrintId ?? 0);
        }

        // Only what a page needs from the sort is kept: the cached entry is charged its serialized
        // size against the shared budget, so a print row is its id and nothing else. A project row
        // carries the figures computed over all of the project's prints above, which a page would
        // otherwise have to recompute.
        var entries = merged
            .Select(x => x.Type == FeedItemType.Project
                ? new GroupedFeedEntry
                {
                    ProjectId = x.ProjectId,
                    ProjectSortDate = x.SortDate,
                    FilteredPrintCount = hasFilters
                        ? filteredGroupLookup.GetValueOrDefault(x.ProjectId!.Value)
                        : null,
                    ProjectWeightMg = projectFilamentLookup.TryGetValue(x.ProjectId!.Value, out var fw) ? fw : 0L,
                    ProjectVolumeMl = projectVolumeLookup.TryGetValue(x.ProjectId!.Value, out var fv) ? fv : 0.0,
                }
                : new GroupedFeedEntry { PrintId = x.PrintId })
            .ToList();

        return new GroupedFeedOrder { Entries = entries, HasFilters = hasFilters };
    }

    /// <summary>
    /// Phases 5 and 6 of the grouped feed: one page of a <see cref="GroupedFeedOrder"/>, with the
    /// detail of only that page's rows loaded. The order may come from the cache, so it is only
    /// read, never changed.
    /// </summary>
    public async Task<PagedList<GroupedFeedItemDto>> GetGroupedFeedPageAsync(GroupedFeedOrder order, int pageNumber, int pageSize)
    {
        var hasFilters = order.HasFilters;
        var total = order.Entries.Count;
        var pagedKeys = order.Entries
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        // ── Phase 5: Load full detail only for the current page's items ───────────
        // An entry is a project row exactly when it has a project id: the projection and the id
        // are proved together, so nothing below needs .Value.
        var pageProjectGuids = pagedKeys
            .Select(x => x.ProjectId)
            .OfType<Guid>()
            .ToList();

        var pagePrintIds = pagedKeys
            .Where(x => x.ProjectId is null)
            .Select(x => x.PrintId)
            .OfType<long>()
            .ToList();

        // — Project detail via targeted projections (avoids loading all prints per project) —
        Dictionary<Guid, Project> projectEntityLookup;
        Dictionary<Guid, (int PrintCount, int TotalPrintTime, int TotalEstPrintTime)> projectPrintStats;
        Dictionary<Guid, int> projectDefaultImageLookup;
        Dictionary<Guid, List<PrintFilamentSummaryDto>> projectFilamentUsageLookup;
        Dictionary<Guid, List<PrinterSummary>> projectPrinterLookup;

        if (pageProjectGuids.Count > 0)
        {
            var projectEntities = await context.Projects
                .Where(p => pageProjectGuids.Contains(p.Id))
                .AsNoTracking()
                .ToListAsync();
            projectEntityLookup = projectEntities.ToDictionary(p => p.Id);

            var printStatsRows = await context.Prints
                .Where(pr => pr.ProjectId != null && pageProjectGuids.Contains(pr.ProjectId.Value))
                .GroupBy(pr => pr.ProjectId)
                .Select(g => new
                {
                    ProjectId = g.Key,
                    PrintCount = g.Count(),
                    // Already the correct fallback; the estimate just needed the same > 0 guard,
                    // so a corrupt negative estimate cannot subtract from the total.
                    TotalPrintTime = g.Sum(pr =>
                        pr.PrintTimeInSeconds.HasValue && pr.PrintTimeInSeconds > 0
                            ? pr.PrintTimeInSeconds.Value
                            : pr.EstimatedPrintTimeInSeconds.HasValue && pr.EstimatedPrintTimeInSeconds > 0
                                ? pr.EstimatedPrintTimeInSeconds.Value
                                : 0),
                    // Deliberately estimate-only: it answers "what did the slicer predict?", a
                    // DIFFERENT question from TotalPrintTime. Do not turn this into a resolved
                    // value. Guarded > 0 only.
                    TotalEstPrintTime = g.Sum(pr =>
                        pr.EstimatedPrintTimeInSeconds.HasValue && pr.EstimatedPrintTimeInSeconds > 0
                            ? pr.EstimatedPrintTimeInSeconds.Value
                            : 0)
                })
                .AsNoTracking()
                .ToListAsync();
            projectPrintStats = printStatsRows
                // Non-null by the Where; the row is still needed for the value selector, so
                // a Select+OfType unwrap here would discard the three statistics.
                .Where(r => r.ProjectId.HasValue)
                .ToDictionary(
                    r => r.ProjectId!.Value,
                    r => (r.PrintCount, r.TotalPrintTime, r.TotalEstPrintTime));

            var defaultImageRows = await context.ProjectImages
                .Where(i => pageProjectGuids.Contains(i.ProjectId) && i.IsDefault)
                .Select(i => new { i.ProjectId, i.Id })
                .AsNoTracking()
                .ToListAsync();
            projectDefaultImageLookup = defaultImageRows.ToDictionary(i => i.ProjectId, i => i.Id);

            var filamentUsageSums = await context.PrintFilament
                .Where(pf => pf.FilamentId != null && pf.Print.ProjectId != null && pageProjectGuids.Contains(pf.Print.ProjectId.Value))
                .Select(ExpressionSplice.With((PrintFilament pf, double mg) => new { pf.FilamentId, pf.Print.ProjectId, Mg = (long)Math.Round(mg) }, FilamentProfile.UsageRowMg))
                .GroupBy(x => new { x.ProjectId, x.FilamentId })
                .Select(g => new { g.Key.ProjectId, g.Key.FilamentId, Mg = g.Sum(x => x.Mg) })
                .AsNoTracking()
                .ToListAsync();
            var filamentUsageRows = filamentUsageSums
                .Select(r => new { r.ProjectId, r.FilamentId, TotalAmountMg = r.Mg })
                .ToList();

            var uniqueFilamentIds = filamentUsageRows
                .Select(r => r.FilamentId)
                .OfType<Guid>()
                .Distinct()
                .ToList();
            var filamentEntities = uniqueFilamentIds.Count > 0
                ? await context.Filaments
                    .Where(f => uniqueFilamentIds.Contains(f.Id))
                    .Include(f => f.MaterialCategory)
                    .AsNoTracking()
                    .ToListAsync()
                : new List<Filament>();
            var filamentEntityLookup = filamentEntities.ToDictionary(f => f.Id);
            projectFilamentUsageLookup = filamentUsageRows
                // Both ids are proved once, up front, so nothing below needs .Value. A Where
                // cannot do this job: it proves TWO members at a time, and flow analysis does
                // not carry either of them into the lambdas that follow.
                .SelectMany(r => r.ProjectId is { } projectId && r.FilamentId is { } filamentId
                    ? new[] { (ProjectId: projectId, FilamentId: filamentId, r.TotalAmountMg) }
                    : Array.Empty<(Guid ProjectId, Guid FilamentId, long TotalAmountMg)>())
                .GroupBy(r => r.ProjectId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(r => new PrintFilamentSummaryDto
                    {
                        Id = r.FilamentId,
                        Filament = filamentEntityLookup.TryGetValue(r.FilamentId, out var fil)
                            ? mapper.Map<FilamentSummaryDto>(fil)
                            : null,
                        AmountMg = (int?)r.TotalAmountMg,
                        Source = PrintFilament.SourceMeasurement.Weight,
                    }).ToList());

            var printerMapRows = await context.Prints
                .Where(pr => pr.ProjectId != null && pageProjectGuids.Contains(pr.ProjectId.Value))
                .GroupBy(pr => new { pr.ProjectId, pr.PrinterId })
                .Select(g => new
                {
                    g.Key.ProjectId,
                    g.Key.PrinterId,
                    // `?? Estimated ?? 0` is defeated by a stored 0: 0.HasValue is true, so the
                    // webhook's coerced zero would win and suppress a perfectly good estimate.
                    //
                    // The cast is INSIDE the Sum, not around it: `(long)g.Sum(int)` sums in int
                    // and only widens the result, so SQL Server's SUM(int) would overflow before
                    // the conversion could help. Summing longs emits SUM(bigint).
                    PrintTimeInSeconds = g.Sum(p => (long)(
                        p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0 ? p.PrintTimeInSeconds.Value
                        : p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0 ? p.EstimatedPrintTimeInSeconds.Value
                        : 0))
                })
                .AsNoTracking()
                .ToListAsync();
            var uniquePrinterIds = printerMapRows
                .Where(r => r.ProjectId.HasValue)
                .Select(r => r.PrinterId)
                .Distinct()
                .ToList();
            var printerEntities = uniquePrinterIds.Count > 0
                ? await context.Printers
                    .Where(pr => uniquePrinterIds.Contains(pr.Id))
                    .Include(pr => pr.Category!)
                        .ThenInclude(c => c.MaterialCategory)
                    .AsNoTracking()
                    .ToListAsync()
                : new List<Printer>();
            var printerDtoLookup = printerEntities.ToDictionary(
                pr => pr.Id,
                pr => mapper.Map<PrinterSummary>(pr));
            projectPrinterLookup = printerMapRows
                // Non-null by the Where; the row is still needed inside the group projection
                // below, so a Select+OfType unwrap here would discard PrinterId.
                .Where(r => r.ProjectId.HasValue)
                .GroupBy(r => r.ProjectId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(r =>
                          {
                              if (!printerDtoLookup.TryGetValue(r.PrinterId, out var ps)) return null;
                              return new PrinterSummary
                              {
                                  Id = ps.Id,
                                  Name = ps.Name,
                                  Make = ps.Make,
                                  Model = ps.Model,
                                  IsActive = ps.IsActive,
                                  WattageW = ps.WattageW,
                                  Category = ps.Category,
                                  PrintTimeInSeconds = r.PrintTimeInSeconds
                              };
                          })
                          .Where(ps => ps != null)
                          // Restates the element type after the null filter above; the
                          // Where already guarantees it, but flow analysis cannot see that.
                          .Select(ps => ps!)
                          .ToList());
        }
        else
        {
            projectEntityLookup = new Dictionary<Guid, Project>();
            projectPrintStats = new Dictionary<Guid, (int, int, int)>();
            projectDefaultImageLookup = new Dictionary<Guid, int>();
            projectFilamentUsageLookup = new Dictionary<Guid, List<PrintFilamentSummaryDto>>();
            projectPrinterLookup = new Dictionary<Guid, List<PrinterSummary>>();
        }

        var pageStandalonePrints = pagePrintIds.Count > 0
            ? await LoadSummaryRowsAsync(pagePrintIds)
            : [];

        // ── Phase 6: Build DTOs in page-key order ─────────────────────────────────
        var printLookup = pageStandalonePrints.ToDictionary(r => r.Print.Id);

        var pagedItems = pagedKeys.Select(key =>
        {
            if (key.ProjectId is { } projectId)
            {
                if (!projectEntityLookup.TryGetValue(projectId, out var p))
                    return null;

                projectPrintStats.TryGetValue(p.Id, out var stats);

                // Set on every project entry by LoadGroupedFeedOrderAsync.
                var sortDate = key.ProjectSortDate.GetValueOrDefault();

                return new GroupedFeedItemDto
                {
                    Type = "project",
                    SortDate = sortDate,
                    // The UTC civil date of the sort instant is exactly the resolved start
                    // date: an override sorts at UTC midnight of that day, and the derived
                    // cases already reduce to their UTC civil date in ProjectDateResolver.
                    ProjectStartDate = DateOnly.FromDateTime(sortDate.UtcDateTime),
                    ProjectId = p.Id,
                    ProjectName = p.Name,
                    ProjectReference = p.Reference,
                    ProjectStatus = p.Status,
                    PrintCount = stats.PrintCount,
                    FilteredPrintCount = hasFilters ? key.FilteredPrintCount ?? 0 : null,
                    TotalPrintTimeInSeconds = stats.TotalPrintTime,
                    TotalEstimatedPrintTimeInSeconds = stats.TotalEstPrintTime,
                    TotalFilamentWeightMg = key.ProjectWeightMg ?? 0L,
                    TotalFilamentVolumeMl = key.ProjectVolumeMl ?? 0.0,
                    DefaultProjectImageId = projectDefaultImageLookup.TryGetValue(p.Id, out var imgId) ? imgId : 0,
                    FilamentUsage = projectFilamentUsageLookup.TryGetValue(p.Id, out var fu) ? fu : new List<PrintFilamentSummaryDto>(),
                    Printers = projectPrinterLookup.TryGetValue(p.Id, out var printers) ? printers : new List<PrinterSummary>(),
                };
            }
            else
            {
                if (key.PrintId is not { } printId || !printLookup.TryGetValue(printId, out var row))
                    return null;
                var p = row.Print;
                var sortDate = p.StartDate ?? new DateTimeOffset(DateTime.SpecifyKind(p.CreatedDate, DateTimeKind.Utc));
                return new GroupedFeedItemDto
                {
                    Type = "print",
                    SortDate = sortDate,
                    Print = ToSummary(row)
                };
            }
        }).Where(item => item != null).Select(item => item!).ToList();

        return new PagedList<GroupedFeedItemDto>(pagedItems, total, pageNumber, pageSize);
    }

    /// <summary>A print as the lists show it: the columns <see cref="PrintSummaryDTO"/> maps, and no others.</summary>
    private sealed record SummaryRow(Print Print, int CommentCount);

    /// <summary>
    /// Loads prints for a list. The columns are named so that the ones a list never shows stay in
    /// the database, above all the notes, which have no length limit. A column the summary starts
    /// to use must be added here: <c>PrintListRowsTests</c> compares a list row with the mapping of
    /// the whole print.
    /// </summary>
    private Task<List<SummaryRow>> LoadSummaryRowsAsync(IReadOnlyCollection<long> printIds) =>
        context.Prints
            .Where(p => printIds.Contains(p.Id))
            .Include(p => p.Printer)
                .ThenInclude(pr => pr.Category!)
                    .ThenInclude(c => c.MaterialCategory)
            .Include(p => p.FilamentUsage!)
                .ThenInclude(pf => pf.Filament!)
                    .ThenInclude(f => f.MaterialCategory)
            .AsNoTracking()
            .AsSplitQuery()
            .Select(p => new SummaryRow(
                new Print
                {
                    Id = p.Id,
                    Title = p.Title,
                    StartDate = p.StartDate,
                    CreatedDate = p.CreatedDate,
                    CreatedById = p.CreatedById,
                    Status = p.Status,
                    EstimatedPrintTimeInSeconds = p.EstimatedPrintTimeInSeconds,
                    PrintTimeInSeconds = p.PrintTimeInSeconds,
                    ExternalSource = p.ExternalSource,
                    ExternalId = p.ExternalId,
                    ProjectId = p.ProjectId,
                    Project = p.Project,
                    Printer = p.Printer,
                    FilamentUsage = p.FilamentUsage,
                    Images = p.Images,
                },
                p.Comments!.Count()))
            .ToListAsync();

    private PrintSummaryDTO ToSummary(SummaryRow row)
    {
        var dto = mapper.Map<PrintSummaryDTO>(row.Print);
        dto.CommentCount = row.CommentCount;
        return dto;
    }

    /// <summary>
    /// One usage row as get_print reports it, projected in SQL. A named type rather than an
    /// anonymous one so the projection can be built once, from the shared row rule, and spliced
    /// into the print query.
    /// </summary>
    private sealed class McpUsageRow
    {
        public bool Readable { get; init; }
        public Guid? FilamentId { get; init; }
        public string? Name { get; init; }
        public string? Brand { get; init; }
        public string? Material { get; init; }
        public string? Color { get; init; }
        public double Mg { get; init; }
        public bool IsEstimated { get; init; }
        public double ActualMg { get; init; }
        public double EstimatedMg { get; init; }
        public string? Notes { get; init; }
        public double? Milliliters { get; init; }

        public static Expression<Func<PrintFilament, McpUsageRow>> For(IReadOnlyCollection<long> workspaceIds) =>
            ExpressionSplice.With<PrintFilament, double, bool, double, double, McpUsageRow>(
                (pf, mg, isEstimated, actualMg, estimatedMg) => new McpUsageRow
                {
                    // Guard on membership, not merely on non-null: a corrupt row can point at a
                    // spool in a workspace the caller is not in, and returning its
                    // brand/material/colour would leak that workspace's data. The quantity lives
                    // on the print's own PrintFilament row, so it is safe to keep.
                    Readable = pf.Filament != null && pf.Filament.WorkspaceId != null
                        && workspaceIds.Contains(pf.Filament.WorkspaceId.Value),
                    FilamentId = pf.FilamentId,
                    // Null-forgiven because this is an EF projection: the null nav is handled
                    // server-side in SQL and never dereferenced in process. The Readable flag
                    // above is what gates the values on the read side.
                    Name = pf.Filament!.DisplayName,
                    Brand = pf.Filament.Brand,
                    Material = pf.Filament.MaterialType,
                    Color = pf.Filament.ColorName,
                    // FilamentProfile's row rule, the same one search_prints and every spool
                    // figure use: a zero or NEGATIVE actual falls through to the estimate, in
                    // whichever measure each side was recorded.
                    Mg = mg,
                    IsEstimated = isEstimated,
                    // Each side on its own, so a caller can see what was actually recorded vs.
                    // estimated. Zero means that side recorded nothing usable.
                    ActualMg = actualMg,
                    EstimatedMg = estimatedMg,
                    Notes = pf.Notes,
                    // The same side Mg resolved to, in milliliters, when that side was recorded
                    // as a volume (resin, printlog-bridge#97). The actual volume counts even with
                    // no spool to give it a weight.
                    Milliliters = pf.Source == PrintFilament.SourceMeasurement.Volume && pf.VolumeMl > 0 ? pf.VolumeMl
                        : actualMg > 0 ? null
                        : pf.EstimatedSource == PrintFilament.SourceMeasurement.Volume && pf.EstimatedVolumeMl > 0 ? pf.EstimatedVolumeMl
                        : null,
                },
                FilamentProfile.UsageRowMg,
                FilamentProfile.UsageRowIsEstimated,
                FilamentProfile.UsageRowActualMg,
                FilamentProfile.UsageRowEstimatedMg);
    }
}

