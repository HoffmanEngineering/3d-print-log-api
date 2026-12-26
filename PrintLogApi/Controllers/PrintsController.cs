using System.ComponentModel.DataAnnotations;
using System.Globalization;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.ApplicationInsights;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Net.Http.Headers;
using PrintLogApi.Authentication;
using PrintLogApi.Authentication.Devices;
using PrintLogApi.Caching;
using PrintLogApi.Exceptions;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Comments;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Models.DTOs.Sitemap;
using PrintLogApi.Models.SortEnums;
using PrintLogApi.Services;
using PrintLogApi.Services.Bridges;
using PrintLogApi.Services.PlanLimits;
using PrintLogApi.Services.PublicPrints;
using PrintLogApi.Services.SlicerSettings;
using PrintLogApi.Workspaces;
using static PrintLogApi.Models.Print;

namespace PrintLogApi.Controllers;

/// <summary>
/// Operations involving Prints, print filament, print images, and print comments.
/// </summary>
[Route("api/[controller]")]
[ApiController]
[Authorize]
public class PrintsController(
    PrintLogContext context,
    IMapper mapper,
    IAuthorizationService authorizationService,
    TelemetryClient telemetry,
    IPrintService printService,
    ICommentService commentService,
    HybridCache cache,
    CachedComputation computation,
    ICacheVersionService cacheVersionService,
    IBlobStorageService blobStorageService,
    IFileAttachmentService fileAttachmentService,
    IImageProcessingService imageProcessing,
    IProcessedImageWriter imageWriter,
    SocialImageLookup socialImages,
    IBridgePrintGuard bridgePrintGuard,
    PublicPrintIndexCache publicPrints,
    IWorkspaceContext workspaceContext,
    IWorkspaceAccess workspaceAccess,
    IPlanLimits planLimits) : ControllerBase
{
    private const string printImageContainerName = BlobContainers.PrintImages;
    private const string PRINT_SUMMARY_CACHE_PREFIX = "print_summary_";

    /// <summary>
    /// List prints, paged, with optional search, filters and sorting.
    /// </summary>
    /// <remarks>
    /// Without `userId`, lists the authenticated user's own prints. With `userId`, lists that user's
    /// public prints, and needs no credentials. Results are paged with `pageNumber` (from 1) and
    /// `pageSize` (default 10, at most 250: a larger value is treated as 250).
    ///
    /// Statuses are integers: `1` Pending, `2` Printing, `3` Success, `4` Cancelled, `5` Failed,
    /// `6` PartialSuccess. `fromDate` and `toDate` must be supplied together.
    /// </remarks>
    /// <param name="pagingRequest">The paging request.</param>
    /// <param name="searchText">Optionally search for text in a print's title or notes.</param>
    /// <param name="filterByPrinterIds">Optionally filter by specific printer ids.</param>
    /// <param name="sortRequest">The sorting request.</param>
    /// <param name="filterByFilamentIds">Optionally filter by specific filament ids.</param>
    /// <param name="filterByStatus">Optionally filter by a specific print status. <see cref="PrintStatus"/></param>
    /// <param name="userId">Optionally search for public</param>
    /// <param name="filterByProjectId">Optionally filter prints belonging to a specific project.</param>
    /// <returns>A Paged List of Print Summaries matching the search criteria.</returns>
    /// <response code="200">A Paged List of Print Summaries matching the search criteria.</response>
    /// <response code="400">Returned if no user is logged in, and no userId is provided.</response>
    [HttpGet("summary")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PagedList<PrintSummaryDTO>>> GetPrintSummary(
        [FromQuery] PagedRequest pagingRequest,
        // Optional filters: absent from the query string means null here today, and must keep
        // meaning that rather than becoming an implicit [Required] 400 (#45). The nullable
        // siblings further down already say the same thing with a `= null` default.
        [FromQuery, MaxLength(50)] string? searchText,
        // The collection filters stay non-nullable: the binder supplies an empty sequence when
        // the query string omits them, and an implicit [Required] is satisfied by that.
        [FromQuery] IEnumerable<long> filterByPrinterIds,
        [FromQuery] SortRequest<PrintSummarySortColumn> sortRequest,
        [FromQuery] IEnumerable<Guid> filterByFilamentIds,
        [FromQuery] Print.PrintStatus? filterByStatus,
        [FromQuery] long? userId,
        [FromQuery] Guid? filterByProjectId = null,
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        [FromQuery] IEnumerable<Print.PrintStatus>? filterByStatuses = null,
        [FromQuery] IEnumerable<Guid>? filterByProjectIds = null)
    {

        long? currentUserId = User.GetUserId();

        if (!userId.HasValue && !currentUserId.HasValue)
        {
            return BadRequest("User is not logged in, and summary is not filtered by a specific userId. Please log in and try again.");
        }

        // A one-sided range must be rejected, not ignored: silently returning unbounded
        // results for ?fromDate=... alone looks like a filter that ran and found everything.
        // Matches AnalyticsFilter.Validate, so both endpoints answer the same way.
        if (fromDate.HasValue != toDate.HasValue)
        {
            return BadRequest("fromDate and toDate must be supplied together.");
        }

        if (fromDate.HasValue && toDate.HasValue && fromDate >= toDate)
        {
            return BadRequest("fromDate must be earlier than toDate.");
        }

        // Fold the legacy scalar parameters into the collections so downstream has one code
        // path and so ?filterByStatus=Success and ?filterByStatuses=Success share a cache entry.
        var statuses = (filterByStatuses ?? Enumerable.Empty<Print.PrintStatus>()).ToList();
        if (filterByStatus.HasValue && !statuses.Contains(filterByStatus.Value))
        {
            statuses.Add(filterByStatus.Value);
        }

        var projectIds = (filterByProjectIds ?? Enumerable.Empty<Guid>()).ToList();
        if (filterByProjectId.HasValue && !projectIds.Contains(filterByProjectId.Value))
        {
            projectIds.Add(filterByProjectId.Value);
        }

        // Someone else's id is a visitor reading that user's public prints; otherwise this is the
        // caller's own list, which is their active workspace.
        return userId.HasValue && userId != currentUserId
            ? await SummaryPageAsync(pagingRequest, searchText, sortRequest, filterByPrinterIds, filterByFilamentIds,
                                     statuses, projectIds, fromDate, toDate, publicPrintsOf: userId, workspaceId: null)
            : await SummaryPageAsync(pagingRequest, searchText, sortRequest, filterByPrinterIds, filterByFilamentIds,
                                     statuses, projectIds, fromDate, toDate, publicPrintsOf: null,
                                     workspaceId: (await workspaceContext.GetCallerAsync(HttpContext.RequestAborted))?.ActiveWorkspaceId);
    }

    /// <summary>
    /// One page of print summaries, from the cache when it may be. Either a visitor's view of
    /// someone's public prints (<paramref name="publicPrintsOf"/>), or a member's view of a
    /// workspace (<paramref name="workspaceId"/>), which the caller has checked they may read.
    /// </summary>
    private async Task<PagedList<PrintSummaryDTO>> SummaryPageAsync(
        PagedRequest pagingRequest,
        string? searchText,
        SortRequest<PrintSummarySortColumn> sortRequest,
        IEnumerable<long> filterByPrinterIds,
        IEnumerable<Guid> filterByFilamentIds,
        List<Print.PrintStatus> statuses,
        List<Guid> projectIds,
        DateTimeOffset? fromDate,
        DateTimeOffset? toDate,
        long? publicPrintsOf,
        long? workspaceId)
    {
        var currentUserId = User.GetUserId();

        // A reader who is not the owner is cached only for the shapes the public pages send;
        // anything else would let one visitor fill the shared cache by varying a query value.
        // Same condition as SearchPrintSummary's "someone else's public prints".
        var viewerIsOwner = publicPrintsOf is null;
        if (!PrintSummaryCachePolicy.ShouldCache(viewerIsOwner, pagingRequest, searchText, filterByPrinterIds,
                                                 filterByFilamentIds, sortRequest, statuses, projectIds,
                                                 fromDate, toDate))
        {
            // The injected service is safe here: nothing else shares this computation.
            return await printService.SearchPrintSummary(pagingRequest, searchText, sortRequest, filterByPrinterIds,
                                                         filterByFilamentIds, statuses, publicPrintsOf, currentUserId,
                                                         workspaceId, projectIds,
                                                         fromDate, toDate);
        }

        // A member's list is workspace data; a visitor's view of someone's public prints stays on
        // that user's version. Null-forgiven: without an id to list, the caller is signed in.
        var targetUserId = publicPrintsOf ?? currentUserId!.Value;
        var version = viewerIsOwner && workspaceId is { } listed
            ? cacheVersionService.WorkspaceAndUserVersion(listed, targetUserId)
            : cacheVersionService.GetUserCacheVersion(targetUserId);
        var cacheKey = GenerateCacheKey(targetUserId, currentUserId, version, pagingRequest, searchText,
                                        filterByPrinterIds, filterByFilamentIds, sortRequest, statuses, projectIds,
                                        fromDate, toDate);

        // Stampede protection is the point of routing this through HybridCache: concurrent
        // misses on one key run SearchPrintSummary once between them. The cold window is not
        // hypothetical here — every write bumps the user's cache version, which invalidates
        // every summary key they have, so the misses arrive together.
        //
        // The sliding expiration the hand-rolled entry carried is gone: HybridCache exposes an
        // absolute lifetime only. That shortens the life of a repeatedly-read entry from
        // "15 minutes, extended while in use" to a flat 15 minutes, which costs an extra query
        // on a hot key every 15 minutes and is not worth reproducing by hand.
        //
        // IPrintService is resolved from CachedComputation's scope rather than the injected
        // instance: the winning caller's factory serves every joiner on this key, so it must not
        // run on a DbContext that is disposed the moment that one request ends. Read
        // CachedComputation before changing this.
        return await cache.GetOrCreateAsync(
            cacheKey,
            ct => computation.RunAsync(
                (services, _) => services.GetRequiredService<IPrintService>()
                    .SearchPrintSummary(pagingRequest, searchText, sortRequest, filterByPrinterIds,
                                        filterByFilamentIds, statuses, publicPrintsOf, currentUserId, workspaceId,
                                        projectIds, fromDate, toDate),
                ct),
            SummaryCacheOptions,
            cancellationToken: HttpContext.RequestAborted);
    }

    /// <summary>
    /// List a project's prints, newest start date first.
    /// </summary>
    /// <remarks>
    /// The same page as `GET /api/Prints/summary` with `filterByProjectId`, for a caller that
    /// knows only the project's id. A member of the project's workspace gets every print in the
    /// project, whichever workspace is active; anyone else gets its creator's public ones, and
    /// needs no credentials.
    /// </remarks>
    /// <param name="projectId">The project's id.</param>
    /// <param name="pagingRequest">The paging request.</param>
    /// <response code="200">The project's prints that the caller may see.</response>
    /// <response code="403">Returned if the project is private and the caller is not in its workspace.</response>
    /// <response code="404">Returned if no project has this id.</response>
    [HttpGet("/api/Projects/{projectId:guid}/prints")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PagedList<PrintSummaryDTO>>> GetProjectPrints(
        Guid projectId, [FromQuery] PagedRequest pagingRequest)
    {
        var project = await context.Projects
            .Where(p => p.Id == projectId)
            .Select(p => new { p.CreatedById, p.ViewStatus, p.WorkspaceId })
            .SingleOrDefaultAsync(HttpContext.RequestAborted);
        if (project == null)
        {
            return NotFound();
        }

        // The project page's own rule (ProjectsController.GetProjectById).
        var isMember = await workspaceContext.GetCallerAsync(HttpContext.RequestAborted) is { } caller
            && workspaceAccess.Can(caller, project.WorkspaceId, WorkspaceAction.Read);
        if (!isMember && !Project.IsViewableByNonOwner(project.ViewStatus))
        {
            return Forbid();
        }

        // The same page as the summary action, so which prints a visitor sees, what is cached and
        // under which key stay decided in one place. The two requests share cache entries. A member
        // reads the project's own workspace, not the active one: a link opens the same project
        // whichever workspace they were last in.
        return await SummaryPageAsync(
            pagingRequest,
            searchText: null,
            new SortRequest<PrintSummarySortColumn>
            {
                SortColumn = PrintSummarySortColumn.StartDate,
                SortDirection = SortDirection.Desc,
            },
            filterByPrinterIds: [],
            filterByFilamentIds: [],
            statuses: [],
            projectIds: [projectId],
            fromDate: null,
            toDate: null,
            publicPrintsOf: isMember ? null : project.CreatedById,
            workspaceId: isMember ? project.WorkspaceId : null);
    }

    private static readonly HybridCacheEntryOptions SummaryCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(15),
        LocalCacheExpiration = TimeSpan.FromMinutes(15),
    };


    /// <summary>
    /// Get Print Statistics for the current user.
    /// </summary>
    /// <returns></returns>
    [HttpGet("stats")]
    [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Client, NoStore = false)]
    public async Task<ActionResult<List<PrintStatistic>>> GetPrintStats([FromQuery] DateTimeOffset fromDate, [FromQuery] DateTimeOffset toDate)
    {

        var userId = User.GetUserId();

        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var caller = (await workspaceContext.GetCallerAsync(HttpContext.RequestAborted))!;
        var printStats = await printService.GetPrintStatisticsForWorkspace(caller.ActiveWorkspaceId, fromDate, toDate);

        return printStats;
    }



    /// <summary>
    /// Returns a chronologically interleaved list of project rows and standalone print rows for the current user,
    /// with optional filtering and sorting.
    /// </summary>
    [HttpGet("grouped")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PagedList<GroupedFeedItemDto>>> GetGrouped(
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery, MaxLength(50)] string? searchText = null,
        [FromQuery] IEnumerable<long>? filterByPrinterIds = null,
        [FromQuery] IEnumerable<Guid>? filterByFilamentIds = null,
        [FromQuery] Print.PrintStatus? filterByStatus = null,
        [FromQuery] SortRequest<PrintSummarySortColumn>? sortRequest = null)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
            return Unauthorized();

        var caller = (await workspaceContext.GetCallerAsync(HttpContext.RequestAborted))!;
        var query = new GroupedFeedQuery(
            caller.ActiveWorkspaceId, searchText, filterByPrinterIds?.ToList(), filterByFilamentIds?.ToList(), filterByStatus,
            sortRequest?.SortColumn, sortRequest?.SortDirection);

        // The order, not the page, is what is cached (#309). Building it reads every print the
        // user has, and was 5 to 25 s at the database's busiest; one entry per query now serves
        // every page of it, and a page loads only its own rows. The key carries the user's cache
        // version, so any write that changes the feed starts a new entry, exactly as for the
        // summaries. The factory runs on CachedComputation's scope with HybridCache's token: see
        // CachedComputation.
        var order = await cache.GetOrCreateAsync(
            GroupedFeedCacheKey(query, cacheVersionService.WorkspaceAndUserVersion(caller.ActiveWorkspaceId, userId.Value)),
            (computation, query),
            static (state, token) => state.computation.RunAsync(
                (services, innerToken) => PrintService.LoadGroupedFeedOrderAsync(
                    services.GetRequiredService<PrintLogContext>(), state.query, innerToken),
                token),
            SummaryCacheOptions,
            cancellationToken: HttpContext.RequestAborted);

        // The same cap as PagedRequest (#314); this action binds its page size on its own.
        return Ok(await printService.GetGroupedFeedPageAsync(order, pageNumber, Math.Min(pageSize, PagedRequest.MaxPageSize)));
    }

    /// <summary>
    /// The grouped feed order's cache key. The id lists are sorted and deduplicated, since neither
    /// order nor repeats change the rows. The search text goes last: nothing before it can contain
    /// a colon, so no two queries share a key.
    /// </summary>
    internal static string GroupedFeedCacheKey(GroupedFeedQuery query, string version)
    {
        static string Ids<T>(IEnumerable<T>? ids) =>
            ids is null ? "" : string.Join(",", ids.Distinct().Order());

        return string.Join(":",
            "grouped_feed_order",
            query.WorkspaceId.ToString(CultureInfo.InvariantCulture),
            version,
            query.Status is { } status ? ((int)status).ToString(CultureInfo.InvariantCulture) : "",
            query.SortColumn is { } column ? ((int)column).ToString(CultureInfo.InvariantCulture) : "",
            query.SortDirection is { } direction ? ((int)direction).ToString(CultureInfo.InvariantCulture) : "",
            Ids(query.PrinterIds),
            Ids(query.FilamentIds),
            query.SearchText ?? "");
    }

    /// <summary>
    /// Get a print's full detail by id.
    /// </summary>
    /// <remarks>
    /// Public and unlisted prints can be read without credentials; a private print only by its creator.
    /// Durations are in seconds and filament amounts in milligrams.
    /// </remarks>
    /// <param name="id">The id of a print to query</param>
    /// <returns></returns>
    /// <response code="200">Returns the Print's Detailed information.</response>
    /// <response code="403">
    ///     Returned when the current user (authenticated or not) cannot access the requested print id.
    ///     Normally when the print is marked as private, and the current user cannot access it.
    /// </response>
    /// <response code="404">Returned when a print with that ID does not exist.</response>
    [DeviceAccess(DeviceScopes.PrintsRead)]
    [HttpGet("{id}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> GetPrintById(long id)
    {
        // Only who owns it and who may see it; the projection below reads what is returned.
        var print = await printService.GetPrintForAccessCheck(id);

        if (print == null)
        {
            return NotFound();
        }

        if (!await CanViewPrint(print))
        {
            return Forbid();
        }

        var printDetailDto = await context.Prints
            .Include(p => p.Printer)
            .Include(p => p.Images!)
                .ThenInclude(p => p.File)
            .Include(p => p.Comments!)
                .ThenInclude(p => p.Comment)
            .Include(p => p.FilamentUsage!)
                .ThenInclude(pf => pf.Filament)
            .Where(p => p.Id == id)
            .AsNoTracking()
            .ProjectTo<PrintDetailDTO>(mapper.ConfigurationProvider)
            .FirstOrDefaultAsync();

        // Not provably non-null: the existence check above and this projection are separate
        // queries, so a delete in between yields null here. The null-forgive preserves the
        // pre-existing NullReferenceException rather than papering over the race; closing it
        // properly is a behaviour change, tracked in #57.
        printDetailDto!.Comments = printDetailDto.Comments!.OrderBy(c => c.CreatedDate).ToList();

        // This endpoint serves public and unlisted prints to anyone, so a reader outside the
        // print's workspace gets what the public print page shows (PrintVisitorRedaction): no
        // external pair (it embeds a connector's instance id), none of the workspace's spool
        // data, and no id of a project they could not open, which GET /api/Projects/{id} would
        // confirm with its 403. The workspace's members keep everything, through any credential:
        // the bridge reads its own prints' filamentUsage and filament ids here with a device token.
        var viewer = await workspaceContext.GetCallerAsync(HttpContext.RequestAborted);
        if (viewer is null || !viewer.IsMember(print.Printer.WorkspaceId))
        {
            printDetailDto.ExternalSource = null;
            printDetailDto.ExternalId = null;
            printDetailDto.ConnectionDisplayName = null;
            PrintVisitorRedaction.RedactFilamentUsage(printDetailDto.FilamentUsage);

            if (printDetailDto.ProjectId is { } projectId)
            {
                var project = await context.Projects
                    .Where(p => p.Id == projectId)
                    .Select(p => new { p.ViewStatus, p.WorkspaceId })
                    .AsNoTracking()
                    .FirstOrDefaultAsync();

                if (project is null || PrintVisitorRedaction.HidesProject(project.ViewStatus, project.WorkspaceId, viewer))
                {
                    printDetailDto.ProjectId = null;
                }
            }
        }

        return printDetailDto;
    }

    /// <summary>
    /// Find one of your prints by the id a connector logged it under.
    /// </summary>
    /// <remarks>
    /// `source` is the connector (`moonraker`, `octoprint`…) and `id` its job id, the same pair
    /// sent as `externalSource` and `externalId` when the print was created. Neither is
    /// case-sensitive: `ABc1` finds a print logged as `abC1`.
    /// </remarks>
    /// <param name="source">The connector the print was logged from.</param>
    /// <param name="id">The job's id in that connector.</param>
    /// <response code="200">The print's detail.</response>
    /// <response code="400">Returned when `source` or `id` is missing.</response>
    /// <response code="404">Returned when you have no print with that pair.</response>
    [HttpGet("external")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> GetPrintByExternalId([FromQuery] string? source, [FromQuery] string? id)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(id))
        {
            return BadRequest("source and id are both required.");
        }

        var normalizedSource = ExternalPrintIds.NormalizeSource(source);
        var normalizedId = ExternalPrintIds.NormalizeId(id);
        var printId = await context.Prints
            .Where(p => p.CreatedById == userId && p.ExternalSource == normalizedSource && p.ExternalId == normalizedId)
            .Select(p => (long?)p.Id)
            .FirstOrDefaultAsync();

        // Scoped to the caller, so another user's pair is indistinguishable from an unknown one.
        return printId is { } found ? await GetPrintById(found) : NotFound();
    }

    /// <summary>
    ///     Generate a print report for the current user.
    /// </summary>
    /// <returns>Returns a octet-stream containing a comma-separated value (.csv) file with a report of the current user's print information.</returns>
    /// <response code="200">Returns a octet-stream containing a comma-separated value (.csv) file with a report of the current user's print information.</response>
    /// <response code="401">Returned when no user is currently authenticated.</response>
    [HttpGet("csv")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllPrintDetailsAsCsv(CancellationToken cancellationToken)
    {
        long? currentUserId = User.GetUserId();

        if (!currentUserId.HasValue)
        {
            return Unauthorized();
        }

        // Written straight to the response body instead of returning a File() result: the service
        // streams rows as it reads them, so there is no Stream to hand back. The headers therefore
        // have to be set before the first byte goes out. Content type stays application/octet-stream
        // — text/csv is arguably more correct but is a caller-visible change (see #65).
        //
        // The cost of streaming: once bytes have gone out the status code is fixed, so a fault
        // partway through the result set truncates a 200 rather than becoming a 500. The service
        // pulls the first row before writing anything, which keeps the whole "the query failed"
        // class (SQL errors, timeouts, projection faults) reporting as a 500 the way it did when
        // the export was buffered; only a fault after the first row can truncate. That residual
        // case is accepted here — buffering the report to make it impossible is precisely the
        // O(total prints) allocation #65 removed.
        var contentDisposition = new ContentDispositionHeaderValue("attachment");
        contentDisposition.SetHttpFileName("PrintReports.csv");

        Response.ContentType = "application/octet-stream";
        Response.Headers.ContentDisposition = contentDisposition.ToString();

        var caller = (await workspaceContext.GetCallerAsync(HttpContext.RequestAborted))!;
        await printService.WritePrintReportAsCsvForWorkspace(caller.ActiveWorkspaceId, Response.Body, cancellationToken);

        return new EmptyResult();
    }


    /// <summary>
    /// Replace a print's details.
    /// </summary>
    /// <remarks>
    /// Replaces the whole print rather than patching it: read the print with `GET /api/Prints/{id}`,
    /// change the fields you need, and send the whole object back. The last request wins.
    /// </remarks>
    /// <param name="id">The ID of the print to update.</param>
    /// <param name="printDTO">The new print detail information.</param>
    /// <response code="200">The newly-updated Print Detail information.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    /// <response code="403">Returned when the current authenticated user does not have access to update the requested print.</response>
    /// <response code="404">Returned when the printDTO is not valid, or if the printDTO's ID does not match the ID in the route.</response>
    [HttpPut("{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> PutPrint(long id, PutPrintDetailDto printDTO)
    {
        if (id != printDTO.Id)
        {
            return BadRequest("ID in route does not match body.");
        }

        // Who may edit it, only: UpdatePrint loads what it changes.
        var existingPrint = await printService.GetPrintForAccessCheck(id);

        if (existingPrint == null)
        {
            return NotFound();
        }

        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        if (!await CanEditPrintAsync(existingPrint.Printer.WorkspaceId, existingPrint.CreatedById))
        {
            return Forbid();
        }

        try
        {
            var updatedPrint = await printService.UpdatePrint(id, printDTO, userId.Value);

            // Members other than the caller read the print in the workspace's summaries, and a
            // legacy print's creator and printer owner in their own.
            InvalidateAffectedCaches(existingPrint.Printer.WorkspaceId, userId.Value, existingPrint.CreatedById, existingPrint.Printer.UserId);

            return CreatedAtAction("GetPrintById", new { id = existingPrint.Id }, mapper.Map<PrintDetailDTO>(updatedPrint));
        }
        catch (UserCannotAccessPrinterException)
        {
            return BadRequest();
        }
        catch (UserCannotAccessFilamentException)
        {
            // As PATCH and complete answer it (EditPrint).
            return BadRequest("A filament does not belong to the current user.");
        }
        catch (DoesNotExistException)
        {
            return NotFound();
        }



    }

    /// <summary>
    /// Change some of a print's details.
    /// </summary>
    /// <remarks>
    /// Send only the fields to change; a field left out, or sent as null, keeps its value. To null
    /// out `startDate`, `estimatedPrintTimeInSeconds`, `printTimeInSeconds`, `notes`, `url`,
    /// `fileName` or `projectId`, name it in `clear`. Setting and clearing the same field is a 400.
    /// `filamentUsage`, when sent, replaces every usage row, and remaining filament moves by the
    /// net difference. Unlike `PUT`, a patch cannot undo an edit somebody else made to another field.
    /// </remarks>
    /// <param name="id">The ID of the print to update.</param>
    /// <param name="patch">The fields to change.</param>
    /// <response code="200">The updated print.</response>
    /// <response code="400">The patch is invalid, or names a printer or filament the caller does not own.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    /// <response code="403">Returned when the caller may not edit this print.</response>
    /// <response code="404">Returned when the print, or the project named, does not exist.</response>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPatch("{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> PatchPrint(long id, PatchPrintDto patch)
    {
        return await EditPrint(id, userId => printService.PatchPrint(id, patch, userId));
    }

    /// <summary>
    /// Record how a print ended.
    /// </summary>
    /// <remarks>
    /// For connectors reporting a finished job. Sets `status` (Success `3`, Cancelled `4`, Failed
    /// `5` or PartialSuccess `6`) and `printTimeInSeconds`, and merges `filamentUsage` into the
    /// print's rows by `filamentId`: actual values are set, estimates and notes are kept, and a
    /// filament not yet on the print is added. Rows with no `filamentId` are matched in order
    /// against the print's unlinked rows. `endedAt` fills in the duration from the start date, or
    /// the start date from the duration, when one is missing. Every other field is left alone,
    /// and repeating the call is safe: remaining filament changes by the net difference only.
    ///
    /// Each usage row carries `amountMg`, `lengthInM` or `volumeMl`, and `source` (Weight `1`,
    /// Length `2`, Volume `3`) names the measurement; without it, weight wins, then length. A
    /// weight is stored as sent, never converted through length. Set `actualIsEstimate` when the
    /// figures are the slicer's estimate rather than a measurement (a printer that reports only
    /// that): the spool is still charged, but accuracy analytics leave the row out. Left out, a
    /// row is measured.
    /// </remarks>
    /// <param name="id">The ID of the print.</param>
    /// <param name="completion">How the print ended.</param>
    /// <response code="200">The updated print.</response>
    /// <response code="400">The body is invalid, `endedAt` is before the start date or out of range, or a filament is not the caller's.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    /// <response code="403">Returned when the caller may not edit this print.</response>
    /// <response code="404">Returned when the print does not exist.</response>
    /// <response code="409">Overlapping requests kept finishing the print first. Retrying replays against the finished print.</response>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPost("{id}/complete")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintDetailDTO>> CompletePrint(long id, CompletePrintDto completion)
    {
        return await EditPrint(id, userId => printService.CompletePrint(id, completion, userId));
    }

    /// <summary>
    /// Link a connector's job to a print that is already Printing.
    /// </summary>
    /// <remarks>
    /// For connectors that report a job the slicer uploader, the Cura plugin or a hand entry has
    /// already logged. Find the print with `GET /api/Prints/claimable`, then claim it instead of
    /// creating a second one. Sets `externalSource` and `externalId` (same rules as on create),
    /// the connection named by `connectionInstanceId` when it is yours, and `startDate` when the
    /// print has none, and `fileHash` (as on create) when the print has none: a hash it already
    /// has, such as OctoPrint's SHA-1, is kept. The print keeps its title, notes, usage rows and
    /// how it was created. Finish it with `POST /api/Prints/{id}/complete`.
    ///
    /// Only your own print can be claimed, only while it is Printing (`2`) and not yet linked to a
    /// job. Claiming again with the same pair returns the print unchanged, so retries are safe. A
    /// different pair, a print that is no longer Printing, or a pair already on another of your
    /// prints is a `409`; in the last case `printId` in the body names that print. After a claim,
    /// `POST /api/Prints` with the same pair returns this print rather than creating one.
    /// </remarks>
    /// <param name="id">The ID of the print.</param>
    /// <param name="claim">The job claiming it.</param>
    /// <response code="200">The claimed print. When a paired bridge claims for a printer another of your bridges watches, and that bridge already logged the same job, it is that print instead, unchanged.</response>
    /// <response code="400">The pair is missing, blank, or uses the reserved `mcp` source, or `fileHash` is malformed.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    /// <response code="403">Returned when the print is not yours.</response>
    /// <response code="404">Returned when the print does not exist.</response>
    /// <response code="409">The print is linked to another job or not Printing, or the job is already another print.</response>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPost("{id}/claim")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrintDetailDTO>> ClaimPrint(long id, ClaimPrintDto claim)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        // A device claims only prints in the workspace it was paired into.
        if (await context.Prints.Where(p => p.Id == id).Select(p => new { p.Printer.WorkspaceId }).FirstOrDefaultAsync(HttpContext.RequestAborted) is { } target
            && !CredentialReaches(target.WorkspaceId))
        {
            return Forbid();
        }

        if (DeviceGrantClaim.Get(User) is { } grantId)
        {
            var decision = await bridgePrintGuard.CheckClaimAsync(userId, grantId, id, claim, HttpContext.RequestAborted);
            TrackSharedJob(grantId, decision, "claim");
            if (decision is { Verdict: BridgePrintVerdict.UsePrint, PrintId: { } sameJob }
                && await printService.GetPrintById(sameJob) is { } logged)
            {
                return Ok(mapper.Map<PrintDetailDTO>(logged));
            }
        }

        try
        {
            var result = await printService.ClaimPrint(id, claim, userId);
            return Ok(mapper.Map<PrintDetailDTO>(result.Print));
        }
        catch (DoesNotExistException)
        {
            return NotFound();
        }
        catch (ForbiddenException)
        {
            return Forbid();
        }
        catch (BadRequestException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (PrintClaimConflictException ex)
        {
            var problem = ProblemDetailsFactory.CreateProblemDetails(
                HttpContext,
                statusCode: StatusCodes.Status409Conflict,
                title: "Print cannot be claimed",
                detail: ex.Message);
            if (ex.ConflictingPrintId is { } printId)
            {
                problem.Extensions["printId"] = printId;
            }

            return new ObjectResult(problem)
            {
                StatusCode = StatusCodes.Status409Conflict,
                ContentTypes = { "application/problem+json" },
            };
        }
    }

    /// <summary>
    /// List your prints on a printer that a connector could claim.
    /// </summary>
    /// <remarks>
    /// Prints that are Printing and not yet linked to a connector's job, newest first. Match one to
    /// the job by `fileHash` (lowercase hex: the file's SHA-1 or a connector's file identity, so
    /// compare it only with hashes from the same source) or `fileName`, then claim it with
    /// `POST /api/Prints/{id}/claim`. `hasSlicerSettings` says whether the print already has its
    /// slicer settings recorded, so a connector can skip sending its own. Usage rows carry the
    /// `slot` each material was fed from, where known.
    /// </remarks>
    /// <param name="printerId">The printer the job is running on.</param>
    /// <param name="createdAfter">Only prints created after this instant, e.g. a little before the job started.</param>
    /// <param name="limit">The most prints to return, 1 to 100. Defaults to 20.</param>
    /// <param name="cancellationToken">Cancelled when the caller disconnects.</param>
    /// <response code="200">The claimable prints. Empty when there are none, or the printer is not yours.</response>
    /// <response code="400">Returned when `printerId` is missing or `limit` is out of range.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    [DeviceAccess(DeviceScopes.PrintsRead)]
    [HttpGet("claimable")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<ClaimablePrintDto>>> GetClaimablePrints(
        [FromQuery, BindRequired] long printerId,
        [FromQuery] DateTimeOffset? createdAfter,
        [FromQuery, Range(1, 100)] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        if (await workspaceContext.GetCallerAsync(cancellationToken) is not { } caller)
        {
            return Unauthorized();
        }

        return await printService.GetClaimablePrints(caller.ActiveWorkspaceId, printerId, createdAfter, limit, cancellationToken);
    }

    /// <summary>
    /// Largest body the slicer-settings action reads. The fields are capped separately, in bytes of
    /// text; this leaves room for JSON escaping, which can grow ASCII text up to sixfold
    /// (<c>\u0001</c>), so a block under its own cap is never refused by the server first.
    /// </summary>
    private const int MaxSlicerSettingsRequestBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Record a print's slicer settings from a connector.
    /// </summary>
    /// <remarks>
    /// For connectors that read the G-code a print came from. Send `configBlock`, the
    /// `; key = value` settings the slicer wrote (at most 512 KiB), with `header`, the start of
    /// the file through `; HEADER_BLOCK_END` (at most 64 KiB), which names the slicer and its
    /// version. OrcaSlicer, PrusaSlicer, Bambu Studio, FLSun Slicer and Anycubic Slicer Next are
    /// read; Anycubic Slicer Next only with its header. When there is no block, send `metadata`,
    /// the summary Moonraker extracts; its `slicer` is then required. With a block, `metadata`
    /// only fills in what the block lacks: the version, and the slicer when there is no header.
    ///
    /// The print gets its slicer and version, and the settings note the Slic3r uploader would
    /// write, added to the print's notes under a `--- Slicer settings (…) ---` heading. The user's
    /// own notes are kept. How the print was logged (`source`, `externalSource`) does not change.
    /// Host and credential settings (`print_host`, `printhost_*`, anything with `apikey`,
    /// `password`, `token`, `secret` or `user` in its name, `post_process`) are removed before
    /// anything is parsed or stored; the block itself is never stored.
    ///
    /// Sending again is safe: it replaces the settings and the note an earlier call recorded. A
    /// print whose settings came from the Cura plugin or the Slic3r uploader keeps them, and the
    /// call is a `409`; `hasSlicerSettings` on `GET /api/Prints/claimable` says so up front.
    /// Errors never change the print. Only your own print's settings can be sent.
    /// </remarks>
    /// <param name="id">The ID of the print.</param>
    /// <param name="settings">The settings block, the metadata summary, or both.</param>
    /// <param name="slicerSettingsService">Records the settings.</param>
    /// <param name="cancellationToken">Cancelled when the caller disconnects.</param>
    /// <response code="200">What was recorded.</response>
    /// <response code="400">Neither field was sent, the block holds no settings and there is no metadata, or the metadata has no slicer.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    /// <response code="404">Returned when the print does not exist or is not yours.</response>
    /// <response code="409">The print's settings came from a slicer plugin.</response>
    /// <response code="413">`configBlock` is over 512 KiB or `header` over 64 KiB.</response>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPost("{id}/slicer-settings")]
    [RequestSizeLimit(MaxSlicerSettingsRequestBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult<PrintSlicerSettingsResultDto>> PostSlicerSettings(
        long id,
        PrintSlicerSettingsDto settings,
        [FromServices] IPrintSlicerSettingsService slicerSettingsService,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        // Checked here, not with [StringLength], so an oversized field is a 413 like an oversized
        // body, not a 400 a connector would read as malformed.
        if (TooLarge(settings.ConfigBlock, PrintSlicerSettingsDto.MaxConfigBlockBytes))
        {
            return Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Slicer settings are too large",
                detail: $"configBlock is over {PrintSlicerSettingsDto.MaxConfigBlockBytes / 1024} KiB. Send only the settings block, not the toolpaths.");
        }
        if (TooLarge(settings.Header, PrintSlicerSettingsDto.MaxHeaderBytes))
        {
            return Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Slicer settings are too large",
                detail: $"header is over {PrintSlicerSettingsDto.MaxHeaderBytes / 1024} KiB. Send the file only through `; HEADER_BLOCK_END`.");
        }

        try
        {
            return await slicerSettingsService.Record(id, settings, userId, cancellationToken);
        }
        catch (DoesNotExistException)
        {
            return NotFound();
        }
        catch (BadRequestException ex)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "No usable slicer settings", detail: ex.Message);
        }
        catch (SlicerSettingsConflictException ex)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Print already has slicer settings", detail: ex.Message);
        }

        static bool TooLarge(string? text, int maxBytes) =>
            // One UTF-16 code unit is at most three UTF-8 bytes, so only a long text needs counting.
            text is { } t && t.Length * 3 > maxBytes && System.Text.Encoding.UTF8.GetByteCount(t) > maxBytes;
    }

    /// <summary>
    /// The access check and error mapping PATCH and complete share with PUT: EditOwnPrint on
    /// one's own print, EditAnyPrint on any, in the print's workspace.
    /// </summary>
    private async Task<ActionResult<PrintDetailDTO>> EditPrint(long id, Func<long, Task<Print>> edit)
    {
        // Two fields, untracked: the edit loads what it changes itself (#202).
        var editors = await printService.GetPrintEditors(id);
        if (editors == null)
        {
            return NotFound();
        }

        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        if (!await CanEditPrintAsync(editors.WorkspaceId, editors.CreatedById))
        {
            return Forbid();
        }

        try
        {
            var updatedPrint = await edit(userId.Value);

            // Same reason as PutPrint.
            InvalidateAffectedCaches(editors.WorkspaceId, userId.Value, editors.CreatedById, editors.PrinterOwnerId);

            return Ok(mapper.Map<PrintDetailDTO>(updatedPrint));
        }
        catch (UserCannotAccessPrinterException)
        {
            return BadRequest("The printer does not belong to the current user.");
        }
        catch (UserCannotAccessFilamentException)
        {
            return BadRequest("A filament does not belong to the current user.");
        }
        catch (BadRequestException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DoesNotExistException)
        {
            return NotFound();
        }
        catch (DbUpdateConcurrencyException)
        {
            // CompletePrint lost the race to finish the print on its retry as well (#199).
            return Conflict();
        }
    }

    /// <summary>
    ///   Update a print with a new PrintStatus.
    /// </summary>
    /// <remarks>
    /// Changes only the status, leaving every other field as it is. Statuses: `1` Pending,
    /// `2` Printing, `3` Success, `4` Cancelled, `5` Failed, `6` PartialSuccess.
    /// </remarks>
    /// <param name="id">The ID of the print to update.</param>
    /// <param name="newStatus">The new Print Status.</param>
    /// <response code="200">The updated Print Detail information.</response>
    /// <response code="403">Returned if the currently authenticated user does not have access to update the requested print.</response>
    /// <response code="404">Returned if no print is found with the requested id.</response>
    [HttpPut("{id}/status/{newStatus}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> UpdatePrintStatus(long id, PrintStatus newStatus)
    {

        // Who may edit it, only: the service loads the print that is changed and returned.
        var existingPrint = await printService.GetPrintForAccessCheck(id);

        if (existingPrint == null)
        {
            return NotFound();
        }

        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }
        if (!await CanEditPrintAsync(existingPrint.Printer.WorkspaceId, existingPrint.CreatedById))
        {
            return Forbid();
        }

        try
        {
            var updatedPrint = await printService.UpdatePrintStatus(id, newStatus, userId.Value);

            // Same reason as PutPrint.
            InvalidateAffectedCaches(existingPrint.Printer.WorkspaceId, userId.Value, existingPrint.CreatedById, existingPrint.Printer.UserId);

            return CreatedAtAction("GetPrintById", new { id = existingPrint.Id }, mapper.Map<PrintDetailDTO>(updatedPrint));
        }
        catch (DoesNotExistException)
        {
            return NotFound();
        }
        catch (UserCannotAccessFilamentException)
        {
            return BadRequest("Selected filament does not belong to currently logged in user.");
        }

    }

    /// <summary>
    ///     Apply one set of field values to many prints in a single request.
    /// </summary>
    /// <remarks>
    ///     Every field is optional and omitted fields are left untouched. Enum values are
    ///     integers. The request is a 200 even when individual ids could not be acted on;
    ///     the response body reports each id as succeeded or failed.
    /// </remarks>
    /// <param name="dto">The ids to update and the values to apply.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <response code="200">The per-id outcome of the operation.</response>
    /// <response code="400">The request as a whole was invalid. Nothing was written.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    [HttpPost("bulk-update")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BulkPrintResultDto>> BulkUpdatePrints(
        BulkUpdatePrintsDto dto, CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        BulkPrintOperationResult operation;
        try
        {
            operation = await printService.BulkUpdatePrints(userId.Value, dto, cancellationToken);
        }
        catch (BulkRequestInvalidException ex)
        {
            // ProblemDetails, not BadRequest(string): one schema for every phase-one
            // rejection, so the client can always read `detail`.
            return Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        InvalidateBulkCaches(operation);

        // The touched-field list is what makes this event answer "which bulk actions do
        // people actually use", which is the question that justified building them.
        var touchedFields = new List<string>();
        if (dto.Status.HasValue) touchedFields.Add("status");
        if (dto.ProjectId.HasValue) touchedFields.Add("projectId");
        if (dto.ViewStatus.HasValue) touchedFields.Add("viewStatus");
        if (dto.PrinterId.HasValue) touchedFields.Add("printerId");
        if (dto.AllowComments.HasValue) touchedFields.Add("allowComments");
        if (dto.AllowFileDownloads.HasValue) touchedFields.Add("allowFileDownloads");
        touchedFields.AddRange((dto.Clear ?? []).Select(field => $"clear:{field}"));

        // PrintEdit and PrintStatusEdit are property-less counters the single-item paths
        // have always emitted. Once the print list's actions move onto this endpoint those
        // counters would drop to zero for that traffic, so the bulk path emits them per
        // successfully-updated print too. A request that touches the status and something
        // else is honestly both.
        var touchedStatus = dto.Status.HasValue;
        var touchedSomethingElse = touchedFields.Count > (touchedStatus ? 1 : 0);
        foreach (var _ in operation.Response.Succeeded)
        {
            if (touchedStatus)
            {
                telemetry.TrackEvent("PrintStatusEdit");
            }
            if (touchedSomethingElse)
            {
                telemetry.TrackEvent("PrintEdit");
            }
        }

        telemetry.TrackEvent("PrintsBulkUpdated", new Dictionary<string, string>
        {
            { "UserId", userId.Value.ToString(CultureInfo.InvariantCulture) },
            { "Attempted", dto.PrintIds.Count.ToString(CultureInfo.InvariantCulture) },
            { "Succeeded", operation.Response.Succeeded.Count.ToString(CultureInfo.InvariantCulture) },
            { "Failed", operation.Response.Failed.Count.ToString(CultureInfo.InvariantCulture) },
            { "Fields", string.Join(",", touchedFields) }
        });

        return Ok(operation.Response);
    }

    /// <summary>
    ///     Invalidates each distinct user's cached summaries exactly once. Callers pass every
    ///     user a write could be visible to: the caller, the print's creator, and the owner of
    ///     the printer it ran on. A single request can name the same user many times, and each
    ///     invalidation issues a fresh version GUID, so the set is deduplicated before it is
    ///     walked.
    /// </summary>
    private void InvalidateAffectedCaches(long? workspaceId, params long[] userIds)
    {
        foreach (var affectedUserId in userIds.Distinct())
        {
            cacheVersionService.InvalidateUserCache(affectedUserId);
        }
        if (workspaceId is { } id)
        {
            cacheVersionService.InvalidateWorkspaceCache(id);
        }
    }

    private void InvalidateBulkCaches(BulkPrintOperationResult operation)
    {
        InvalidateAffectedCaches(null, [.. operation.AffectedUserIds]);
        foreach (var workspaceId in operation.AffectedWorkspaceIds)
        {
            cacheVersionService.InvalidateWorkspaceCache(workspaceId);
        }
    }

    /// <summary>
    /// Whether the signed-in caller may edit or delete a print: EditOwnPrint on one's own,
    /// EditAnyPrint on any, in the print's workspace (its printer's).
    /// </summary>
    private async Task<bool> CanEditPrintAsync(long? workspaceId, long createdById) =>
        CredentialReaches(workspaceId)
        && await workspaceContext.GetCallerAsync(HttpContext.RequestAborted) is { } caller
        && workspaceAccess.CanEdit(caller, workspaceId, createdById, WorkspaceAction.EditOwnPrint, WorkspaceAction.EditAnyPrint);

    /// <summary>
    /// Whether the request's credential may act in the workspace. A credential bound to one
    /// workspace (a device token, a Spoolman connection) acts only there; a sign-in or a user API
    /// key reaches every workspace its user belongs to.
    /// </summary>
    private bool CredentialReaches(long? workspaceId) =>
        WorkspaceClaimTypes.BoundWorkspaceId(User) is not { } bound || workspaceId == bound;

    private Task<long?> PrinterWorkspaceIdAsync(long printerId) =>
        context.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).FirstOrDefaultAsync(HttpContext.RequestAborted);

    /// <summary>
    ///    Create a new Print.
    /// </summary>
    /// <remarks>
    /// `title` is required, and `printerId` is the id of one of the caller's printers. Durations are
    /// in seconds and filament amounts in milligrams. `status` is an integer (`1` Pending,
    /// `2` Printing, `3` Success, `4` Cancelled, `5` Failed, `6` PartialSuccess), and `viewStatus`
    /// is `1` Public, `2` Unlisted or `3` Private.
    ///
    /// Connectors should send `externalSource` (e.g. `moonraker`) and `externalId` (their job id)
    /// together. Re-sending a pair you already used returns that print with `200` instead of
    /// creating a duplicate, so retries and backfills are safe. On such a replay only the fields a
    /// connector owns are applied (`status`, the durations, the filament totals and the usage
    /// rows), and only when sent; the title, notes and every other field keep any edits the user
    /// made. A replay with `status` Pending or Printing, or with no `status`, onto a finished print
    /// changes nothing and returns the print as it is, so a start retried after the finish cannot
    /// undo it. `mcp` is reserved.
    ///
    /// `fileHash` is optional: 40 hex digits (20 bytes) identifying the G-code file, either its
    /// SHA-1 or a connector's own identity for it. A replay never changes it.
    /// </remarks>
    /// <param name="print">The print details to create.</param>
    /// <response code="200">Returned when `externalSource`/`externalId` matched one of your prints, containing that print. Also, for a paired bridge, when the job is evidently one another of your bridges already logged (same file, nearly the same start): a printer two bridges watch, or a job running when the printer moved. That print is returned, and the bridge finishes it with its own `complete`.</response>
    /// <response code="201">Returned if the create was successful, containing the new Print Detail information.</response>
    /// <response code="400">Returned if the new Print is not valid, including a malformed `fileHash`. Inspect Problem Details object for message as to what failed validation.</response>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PrintDetailDTO>> PostPrint(AddPrintDTO print)
    {
        var userId = User.GetUserId();

        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        // A bridge reports only on printers in its own workspace (spec section 6.4), even ones
        // its user may log prints on from the web app. Today's answer for a printer not theirs.
        if (WorkspaceClaimTypes.BoundWorkspaceId(User) is not null
            && !CredentialReaches(await PrinterWorkspaceIdAsync(print.PrinterId)))
        {
            return BadRequest();
        }

        if (DeviceGrantClaim.Get(User) is { } grantId)
        {
            var decision = await bridgePrintGuard.CheckCreateAsync(userId.Value, grantId, print, HttpContext.RequestAborted);
            TrackSharedJob(grantId, decision, "create");
            if (decision is { Verdict: BridgePrintVerdict.UsePrint, PrintId: { } sameJob }
                && await printService.GetPrintById(sameJob) is { } logged)
            {
                telemetry.TrackEvent("BridgePrintSameJob", new Dictionary<string, string>
                {
                    ["GrantId"] = grantId.ToString(CultureInfo.InvariantCulture),
                    ["HandedOver"] = decision.HandedOver.ToString(),
                });
                Response.Headers.Location = Url.Action("GetPrintById", null, new { id = logged.Id }, Request.Scheme);
                return Ok(mapper.Map<PrintDetailDTO>(logged));
            }
        }

        try
        {
            // A device token (#148) records what the bridge recorded with an API key before it.
            var sourceCandidate = AuthMethodClaim.IsApiKey(User) || AuthMethodClaim.IsDevice(User) ? PrintSource.ApiKey : PrintSource.Web;
            var (newPrint, wasReplayed) = await printService.CreatePrint(print, userId.Value, sourceCandidate);
            var body = mapper.Map<PrintDetailDTO>(newPrint);

            if (wasReplayed)
            {
                // Absolute, the same URL CreatedAtAction gave the original create.
                Response.Headers.Location = Url.Action("GetPrintById", null, new { id = newPrint.Id }, Request.Scheme);
                return Ok(body);
            }

            telemetry.TrackEvent("PrintAdded");

            cacheVersionService.InvalidateResourceCaches(userId.Value, await PrinterWorkspaceIdAsync(newPrint.PrinterId));

            return CreatedAtAction("GetPrintById", new { id = newPrint.Id }, body);
        }
        catch (UserCannotAccessPrinterException)
        {
            return BadRequest("Selected printer does not belong to currently logged in user.");
        }
        catch (UserCannotAccessFilamentException)
        {
            return BadRequest("Selected filament does not belong to currently logged in user.");
        }

    }



    /// <summary>
    ///     Delete a print permanently. Deleted prints will delete any associated print data, such as comments, filament usage, images, etc.
    /// </summary>
    /// <param name="id">The id of the print to delete.</param>
    /// <response code="200">When the print was deleted successfully.</response>
    /// <response code="401">Returned when the user is unauthorized.</response>
    /// <response code="403">Returned when the current user does not have access to delete/modify the requested print.</response>
    /// <response code="404">Returned if there is no print with the requested id.</response>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintDetailDTO>> DeletePrint(long id)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var existingPrint = await printService.GetPrintById(id);

        if (existingPrint == null)
        {
            return NotFound();
        }


        if (!await CanEditPrintAsync(existingPrint.Printer.WorkspaceId, existingPrint.CreatedById))
        {
            return Forbid();
        }

        await printService.DeletePrint(existingPrint);

        InvalidateAffectedCaches(existingPrint.Printer.WorkspaceId, userId.Value, existingPrint.CreatedById, existingPrint.Printer.UserId);

        var properties = new Dictionary<string, string> {
            { "PrintId", existingPrint.Id.ToString() },
            { "UserId", userId.ToString()! },
            { "PrintCreated", existingPrint.CreatedDate.ToString("O", CultureInfo.InvariantCulture) }
        };
        telemetry.TrackEvent("PrintDeleted", properties);

        return Ok();
    }

    /// <summary>
    ///     Permanently delete many prints in a single request.
    /// </summary>
    /// <remarks>
    ///     Ids that no longer exist are reported as succeeded - the goal state is that the
    ///     print is gone. Only the print's creator may delete it.
    /// </remarks>
    /// <param name="dto">The ids to delete.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <response code="200">The per-id outcome of the operation.</response>
    /// <response code="400">The request as a whole was invalid. Nothing was deleted.</response>
    /// <response code="401">Returned when no user is authenticated.</response>
    [HttpPost("bulk-delete")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BulkPrintResultDto>> BulkDeletePrints(
        BulkDeletePrintsDto dto, CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        BulkPrintOperationResult operation;
        try
        {
            operation = await printService.BulkDeletePrints(userId.Value, dto.PrintIds, cancellationToken);
        }
        catch (BulkRequestInvalidException ex)
        {
            return Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        InvalidateBulkCaches(operation);

        // One PrintDeleted per print, matching the single-item endpoint's payload. Without
        // this, migrating the UI's bulk delete onto this endpoint would silently break
        // every existing report built on PrintDeleted.
        foreach (var deleted in operation.DeletedPrints)
        {
            telemetry.TrackEvent("PrintDeleted", new Dictionary<string, string>
            {
                { "PrintId", deleted.Id.ToString(CultureInfo.InvariantCulture) },
                { "UserId", userId.Value.ToString(CultureInfo.InvariantCulture) },
                { "PrintCreated", deleted.CreatedDate.ToString("O", CultureInfo.InvariantCulture) }
            });
        }

        telemetry.TrackEvent("PrintsBulkDeleted", new Dictionary<string, string>
        {
            { "UserId", userId.Value.ToString(CultureInfo.InvariantCulture) },
            { "Attempted", dto.PrintIds.Count.ToString(CultureInfo.InvariantCulture) },
            { "Succeeded", operation.Response.Succeeded.Count.ToString(CultureInfo.InvariantCulture) },
            { "Failed", operation.Response.Failed.Count.ToString(CultureInfo.InvariantCulture) }
        });

        return Ok(operation.Response);
    }

    /// <summary>
    /// Gets an image attached to a print.
    /// </summary>
    /// <remarks>
    /// Anyone can read an image of a public or unlisted print; an image of a private print only its
    /// creator. Responses carry a strong `ETag` (answering `If-None-Match` with 304) and support
    /// `Range`. An image anyone can read is `Cache-Control: public, max-age=3600`, so shared
    /// caches drop it within an hour of the print being made private; a private print's image is
    /// `private`.
    /// </remarks>
    /// <param name="printId">The Id of the print.</param>
    /// <param name="imageId">The id of the image to retrieve.</param>
    /// <response code="200">The image.</response>
    /// <response code="206">The requested byte range of the image.</response>
    /// <response code="304">The image has not changed since the `ETag` sent in `If-None-Match`.</response>
    /// <response code="403">The print is private and the caller is not its creator.</response>
    /// <response code="404">No such print image.</response>
    [AllowAnonymous]
    [HttpGet("{printId}/image/{imageId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [MediaEndpoint]
    public Task<IActionResult> GetImage(long printId, int imageId)
        => ServePrintImageAsync(printId, imageId, thumbnail: false);

    /// <summary>
    /// Gets the 320px thumbnail of an image attached to a print, for list views.
    /// </summary>
    /// <remarks>
    /// Same access, caching and headers as the image itself. An image stored before thumbnails
    /// existed returns the original instead, so this URL always shows something.
    /// </remarks>
    /// <param name="printId">The Id of the print.</param>
    /// <param name="imageId">The id of the image.</param>
    /// <response code="200">The thumbnail, or the original when the image has none.</response>
    /// <response code="206">The requested byte range.</response>
    /// <response code="304">Unchanged since the `ETag` sent in `If-None-Match`.</response>
    /// <response code="403">The print is private and the caller is not its creator.</response>
    /// <response code="404">No such print image.</response>
    [AllowAnonymous]
    [HttpGet("{printId}/image/{imageId}/thumbnail")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [MediaEndpoint]
    public Task<IActionResult> GetImageThumbnail(long printId, int imageId)
        => ServePrintImageAsync(printId, imageId, thumbnail: true);

    /// <summary>
    /// Gets the link-preview image of a public print: its default image, about 1200px on the long edge.
    /// </summary>
    /// <remarks>
    /// This is the `og:image` the print's `/seo` metadata points at, with a `?v=` that changes
    /// when the image does; the parameter is otherwise ignored. Returns the original when the
    /// image has no social derivative yet. 404, never 403, for a print that is not public (even
    /// to its creator) or has no image, so the endpoint does not reveal which private prints exist.
    /// </remarks>
    /// <param name="id">The Id of the print.</param>
    /// <response code="200">The image.</response>
    /// <response code="206">The requested byte range.</response>
    /// <response code="304">Unchanged since the `ETag` sent in `If-None-Match`.</response>
    /// <response code="404">The print does not exist, is not public, or has no image.</response>
    [AllowAnonymous]
    [HttpGet("{id}/social-image")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [MediaEndpoint]
    public async Task<IActionResult> GetSocialImage(long id)
    {
        var image = await socialImages.ForPrintAsync(id, HttpContext.RequestAborted);
        if (image is null)
            return NotFound();

        return await ImageFileResult.ServeAsync(
            this, blobStorageService, printImageContainerName, image.Served, HttpContext.RequestAborted);
    }

    private async Task<IActionResult> ServePrintImageAsync(long printId, int imageId, bool thumbnail)
    {
        // Only the one image row and the print's visibility, not the print entity.
        var imageData = await context.PrintImages
            .Where(pi => pi.PrintId == printId && pi.Id == imageId)
            .Select(pi => new
            {
                OriginalPath = pi.File.Path,
                pi.ContentType,
                ThumbnailPath = pi.ThumbnailFile != null ? pi.ThumbnailFile.Path : null,
                PrintViewStatus = pi.Print.ViewStatus,
                WorkspaceId = pi.Print.Printer.WorkspaceId,
            })
            .AsNoTracking()
            .SingleOrDefaultAsync(HttpContext.RequestAborted);

        if (imageData == null)
        {
            return NotFound();
        }

        var isPrivate = imageData.PrintViewStatus == Print.PrintViewStatus.Private;
        if (isPrivate && !await IsMemberOfAsync(imageData.WorkspaceId))
        {
            return Forbid();
        }

        var image = thumbnail
            ? StoredImageRef.ThumbnailOrOriginal(
                imageData.ThumbnailPath, imageData.OriginalPath, imageData.ContentType, sharedCacheable: !isPrivate)
            : new StoredImageRef(imageData.OriginalPath, imageData.ContentType, SharedCacheable: !isPrivate);

        return await ImageFileResult.ServeAsync(
            this, blobStorageService, printImageContainerName, image, HttpContext.RequestAborted);
    }

    /// <summary>
    /// Prints have a single "default" image, which is the image used in thumbnails. This is used to mark a specific image as the default image.
    /// </summary>
    /// <param name="printId">The id of the print.</param>
    /// <param name="imageId">The id of the image to make default.</param>
    /// <returns>Ok if the operation was successful.</returns>
    [HttpPost("{printId}/image/{imageId}/set-as-default")]
    public async Task<ActionResult> SetImageAsDefault(long printId, int imageId)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await printService.GetPrintForAccessCheck(printId);

        if (print == null || !await context.PrintImages.AnyAsync(i => i.Id == imageId && i.PrintId == printId))
        {
            return NotFound();
        }

        // Changing the default image is an edit to the print.
        if (!await CanEditPrintAsync(print.Printer.WorkspaceId, print.CreatedById))
        {
            return Forbid();
        }

        await printService.SetDefaultImage(printId, imageId);

        return Ok();
    }

    /// <summary>
    /// Reorder the images attached to a print by assigning a display order to each image.
    /// </summary>
    /// <remarks>
    /// This endpoint requires a <strong>complete</strong> set of image IDs for the print.
    /// Every image currently attached to the print must be included in <paramref name="reorderDto"/> —
    /// partial updates (supplying only a subset of IDs, or including extra IDs) are not supported.
    /// If the supplied set of image IDs does not exactly match the images belonging to the print,
    /// the request is rejected with a 400 Bad Request response.
    /// </remarks>
    /// <param name="printId">The id of the print whose images are being reordered.</param>
    /// <param name="reorderDto">
    /// The complete list of image IDs and their new display order values.
    /// Must contain every image ID that belongs to the print — no more, no less.
    /// </param>
    /// <response code="200">The images were successfully reordered.</response>
    /// <response code="400">
    /// Returned when the supplied image ID set does not exactly match the images attached to the print,
    /// or when the images list is null or empty.
    /// </response>
    /// <response code="403">Returned when the authenticated user does not own the requested print.</response>
    /// <response code="404">Returned when no print is found with the given <paramref name="printId"/>.</response>
    [HttpPut("{printId}/images/reorder")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ReorderImages(long printId, [FromBody] ReorderImagesDto reorderDto)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await context.Prints
            .Include(p => p.Images)
            .Include(p => p.Printer)
            .FirstOrDefaultAsync(p => p.Id == printId);

        if (print == null)
        {
            return NotFound();
        }

        if (!await CanEditPrintAsync(print.Printer.WorkspaceId, print.CreatedById))
        {
            return Forbid();
        }

        if (reorderDto.Images == null || reorderDto.Images.Count == 0)
        {
            return BadRequest("Images list cannot be null or empty");
        }

        // Validate all image IDs belong to this print
        var printImageIds = print.Images!.Select(i => i.Id).ToHashSet();
        var requestedIds = reorderDto.Images.Select(i => i.ImageId).ToHashSet();

        if (!requestedIds.SetEquals(printImageIds))
        {
            return BadRequest("Image IDs do not match print images");
        }

        // Update display order for each image
        foreach (var imageOrder in reorderDto.Images)
        {
            var image = print.Images!.First(i => i.Id == imageOrder.ImageId);
            image.DisplayOrder = imageOrder.DisplayOrder;
        }

        await context.SaveChangesAsync();

        InvalidateAffectedCaches(print.Printer.WorkspaceId, userId.Value, print.CreatedById);

        return Ok();
    }

    /// <summary>
    /// Create a new image and attach it to an existing print. If the "isDefault" param is set to true, then
    /// it will mark the image as the print's default image.
    /// </summary>
    /// <param name="id">The ID of the print to save the image to.</param>
    /// <param name="image">The image file to save.</param>
    /// <param name="isDefault">If true, then mark the new image as the print's default image.</param>
    /// <returns>The created PrintImage with its ID.</returns>
    [DeviceAccess(DeviceScopes.PrintsWrite)]
    [HttpPost("{id}/image")]
    public async Task<ActionResult<PrintImageDto>> PostImage(long id, IFormFile image, [FromForm] bool isDefault = false)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await printService.GetPrintById(id);

        if (print == null)
        {
            return NotFound();
        }

        // Adding an image is an edit to the print.
        if (!await CanEditPrintAsync(print.Printer.WorkspaceId, print.CreatedById))
        {
            return Forbid();
        }

        if (image == null)
        {
            return BadRequest("Image file is required.");
        }

        // A cheap early answer for an obviously wrong file. The decode below is what decides.
        var allowedImageTypes = new[] { "image/jpeg", "image/png", "image/webp" };
        if (!allowedImageTypes.Contains(image.ContentType.ToLowerInvariant()))
        {
            return BadRequest("Only image files are accepted (jpeg, png, webp).");
        }

        const long maxImageSizeBytes = 10 * 1024 * 1024;
        if (image.Length > maxImageSizeBytes)
        {
            return BadRequest("Image must be under 10MB.");
        }

        // Check image limit
        // The printer's workspace decides the cap (spec section 8).
        var maxImages = PlanLimitValues.For(await planLimits.ForResourceAsync(print.Printer.WorkspaceId, print.Printer.UserId, HttpContext.RequestAborted)).MaxImages;
        var existingImageCount = await context.PrintImages.CountAsync(pi => pi.PrintId == id);
        if (existingImageCount >= maxImages)
        {
            return BadRequest($"Maximum of {maxImages} images per print allowed");
        }

        // Decode and re-encode BEFORE touching storage, as printer and material images do: an
        // upload that is not a supported image must not create blobs.
        ProcessedImage processed;
        try
        {
            await using var uploadFileStream = image.OpenReadStream();
            processed = await imageProcessing.ProcessAsync(
                uploadFileStream, ImageProcessingOptions.PrintUploads, HttpContext.RequestAborted);
        }
        catch (InvalidImageException ex)
        {
            return BadRequest(ex.Message);
        }

        var uploadedBlobNames = new List<string>();
        PrintImage printImage;
        try
        {
            var files = await imageWriter.WriteAsync(
                printImageContainerName, processed, userId.Value, uploadedBlobNames, HttpContext.RequestAborted);
            var fileId = files.Original.Id;

            // Calculate next display order
            var maxDisplayOrder = await context.PrintImages
                .Where(pi => pi.PrintId == id)
                .MaxAsync(pi => (int?)pi.DisplayOrder) ?? -1;

            printImage = new PrintImage()
            {
                CreatedById = userId.Value,
                UpdatedById = userId.Value,
                Print = print,
                IsDefault = isDefault,
                DisplayOrder = maxDisplayOrder + 1,
            };
            files.ApplyTo(printImage, processed);
            context.PrintImages.Add(printImage);

            if (isDefault)
            {
                // Set other defaults to false;
                var otherEntities = await context.PrintImages.Where(p => p.PrintId == id && p.IsDefault == true && p.FileId != fileId).ToListAsync();
                otherEntities.ForEach(p => p.IsDefault = false);
            }

            await context.SaveChangesAsync();
        }
        catch
        {
            // The blobs are not covered by the save, so a failed save would orphan them.
            await imageWriter.DeleteBlobsQuietlyAsync(printImageContainerName, uploadedBlobNames);
            throw;
        }

        telemetry.TrackEvent("PrintPictureAdded");

        // Return the created image with its ID so the client can use it for reordering
        var printImageDto = new PrintImageDto
        {
            Id = printImage.Id,
            PrintId = id,
            IsDefault = printImage.IsDefault,
            DisplayOrder = printImage.DisplayOrder
        };

        return CreatedAtAction("GetImage", new { printId = id, imageId = printImage.Id }, printImageDto);
    }

    /// <summary>
    /// Delete an image from a print. If the deleted image was the default, the next image by DisplayOrder is promoted.
    /// </summary>
    /// <param name="printId">The id of the print.</param>
    /// <param name="imageId">The id of the image to remove.</param>
    /// <returns></returns>
    [HttpDelete("{printId}/image/{imageId}")]
    public async Task<ActionResult> RemoveImage(long printId, int imageId)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await context.Prints
            .Include(p => p.Images!)
                .ThenInclude(i => i.File)
            .Include(p => p.Images!)
                .ThenInclude(i => i.ThumbnailFile)
            .Include(p => p.Images!)
                .ThenInclude(i => i.SocialFile)
            .Include(p => p.Printer)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == printId);

        if (print == null)
        {
            return NotFound();
        }

        if (!await CanEditPrintAsync(print.Printer.WorkspaceId, print.CreatedById))
        {
            return Forbid();
        }

        var imageToDelete = print.Images!.FirstOrDefault(i => i.Id == imageId);
        if (imageToDelete == null)
        {
            return NotFound("Image not found");
        }

        var wasDefault = imageToDelete.IsDefault;

        var files = new[] { imageToDelete.File, imageToDelete.ThumbnailFile, imageToDelete.SocialFile }
            .OfType<Models.File>()
            .ToList();
        var blobNames = files
            .Select(f => Path.GetFileName(f.Path))
            .OfType<string>()
            .Where(name => name.Length > 0)
            .ToList();

        context.PrintImages.Remove(imageToDelete);
        context.Files.RemoveRange(files);

        // If deleted image was default, promote next image by DisplayOrder
        if (wasDefault)
        {
            var nextDefault = print.Images!
                .Where(i => i.Id != imageId)
                .OrderBy(i => i.DisplayOrder)
                .FirstOrDefault();

            if (nextDefault != null)
            {
                nextDefault.IsDefault = true;
            }
        }

        await context.SaveChangesAsync();

        // Blobs last: a failed save then leaves an orphaned blob rather than a row pointing at
        // deleted bytes.
        foreach (var blobName in blobNames)
        {
            await blobStorageService.DeleteBlobAsync(printImageContainerName, blobName);
        }

        InvalidateAffectedCaches(print.Printer.WorkspaceId, userId.Value, print.CreatedById);

        return Ok();
    }

    /// <summary>
    /// Create a new comment and attach it to the print.
    /// </summary>
    /// <param name="printId">The ID of the print to comment on.</param>
    /// <param name="newComment">The details of the new comment.</param>
    /// <response code="200">An OK response with the new comment details if the comment was added successfully.</response>
    /// <response code="400">Returned if the request contains bad details, if the print specified does not allow comments, or if it has reached its comment limit.</response>
    /// <response code="403">Returned if the user cannot access the print specified.</response>
    /// <response code="429">Returned, with Retry-After, when the caller has commented on this print too often (CommentLimits).</response>
    [HttpPost("{printId}/comment")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1062:Validate arguments of public methods", Justification = "BindRequired used.")]
    public async Task<ActionResult<CommentDetailDto>> PostPrintComment(long printId, [FromBody, BindRequired] AddCommentDto newComment)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await printService.GetPrintById(printId);

        if (print == null)
        {
            return NotFound();
        }

        // Validation for adding new comments.
        if (!print.AllowComments)
        {
            return BadRequest("Comments are disabled for this print.");
        }

        // Only members of the print's workspace, who can see a private print, may comment on it.
        if (print.ViewStatus == Print.PrintViewStatus.Private && !await IsMemberOfAsync(print.Printer.WorkspaceId))
        {
            return Forbid();
        }

        Comment comment;
        try
        {
            comment = await printService.AddPrintComment(print, newComment.Body!, userId.Value);
        }
        catch (CommentLimitExceededException ex)
        {
            // CommentLimits: 429 with Retry-After for a per-commenter rate, 400 for the print's
            // total, which waiting does not lift.
            var status = ex.RetryAfter.HasValue ? StatusCodes.Status429TooManyRequests : StatusCodes.Status400BadRequest;
            if (ex.RetryAfter is { } wait)
            {
                // Rounded up: a client that honors the header must not come back early.
                Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            var problem = ProblemDetailsFactory.CreateProblemDetails(
                HttpContext,
                statusCode: status,
                title: ex.RetryAfter.HasValue ? "Too many comments" : "Comment limit reached",
                detail: ex.Message);
            problem.Extensions["code"] = ex.RetryAfter.HasValue ? CommentLimits.RateLimitedCode : CommentLimits.TotalReachedCode;
            return new ObjectResult(problem)
            {
                StatusCode = status,
                ContentTypes = { "application/problem+json" },
            };
        }

        // The print's owner and workspace see the count in their lists, whoever commented.
        InvalidateAffectedCaches(print.Printer.WorkspaceId, print.CreatedById);

        // Null-forgiven: the comment was just persisted, so the re-read always finds it.
        var mappedComment = await commentService.GetCommentDetailById(comment.Id);

        return mappedComment!;
    }

    /// <summary>
    /// Delete a Comment from a print. The owner of the Print can remove any comment on that print, while other users can only delete comments they created.
    /// </summary>
    /// <param name="printId">The print ID</param>
    /// <param name="commentId">The comment Id to delete.</param>
    /// <response code="200">An OK response if the deletion was successful.</response>
    /// <response code="403">Returned if the user is not the print owner or the owner of the comment.</response>
    [HttpDelete("{printId}/comment/{commentId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CommentDetailDto>> DeletePrintComment(long printId, long commentId)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var print = await printService.GetPrintById(printId);

        if (print == null)
        {
            return NotFound("Print not found.");
        }

        // Check if print contains the print comment selected.
        var printComment = print.Comments!.Where(pc => pc.CommentId == commentId).SingleOrDefault();

        if (printComment is null)
        {
            return NotFound("Comment not found.");
        }

        // A comment's author may delete it, and so may anyone who can edit any print in the
        // print's workspace (spec section 5: comments stay authored per user).
        var userOwnsPrint = await workspaceContext.GetCallerAsync(HttpContext.RequestAborted) is { } caller
            && workspaceAccess.CanEdit(caller, print.Printer.WorkspaceId, print.CreatedById, WorkspaceAction.EditOwnPrint, WorkspaceAction.EditAnyPrint);
        var userOwnsComment = printComment.Comment.CreatedById == userId.Value;

        if (!(userOwnsPrint || userOwnsComment))
        {
            return BadRequest("Cannot remove other's comments on other's prints.");
        }

        // Delete the print and comment:
        await commentService.DeleteCommentById(commentId);
        InvalidateAffectedCaches(print.Printer.WorkspaceId, print.CreatedById);

        return Ok();
    }

    /// <summary>
    /// Returns an array of all the IDs for public prints, for use with creating and updating sitemaps.
    /// </summary>
    /// <remarks>
    /// Ordered by id. Read from a list refreshed every ten minutes, so a print made public or
    /// private can take that long to appear or drop out.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("public")]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<ActionResult<IEnumerable<long>>> GetPublicPrintIds(CancellationToken cancellationToken)
    {
        telemetry.TrackEvent("PublicPrintsQueried");
        return Ok((await publicPrints.GetAsync(cancellationToken)).Ids);
    }

    /// <summary>
    /// Returns every public print's id with its last-modified time, for the sitemap's lastmod.
    /// </summary>
    /// <remarks>
    /// A sibling of <c>GET public</c> rather than a change to it, so a sitemap generator that still
    /// expects a bare id array keeps working. <c>lastModified</c> is the print's own last save
    /// (UTC) and is null when no trustworthy timestamp exists. Read from the same list as
    /// <c>GET public</c>, refreshed every ten minutes.
    /// </remarks>
    /// <response code="200">The public prints, ordered by id.</response>
    [AllowAnonymous]
    [HttpGet("public/sitemap")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<ActionResult<IEnumerable<SitemapEntryDto>>> GetPublicPrintSitemapEntries(CancellationToken cancellationToken)
    {
        telemetry.TrackEvent("PublicPrintSitemapQueried");
        return (await publicPrints.GetAsync(cancellationToken)).ToSitemapEntries();
    }

    /// <summary>
    /// Generates a SAS URL for uploading a file directly to blob storage. Pro subscription required.
    /// </summary>
    /// <param name="id">The ID of the print to attach the file to.</param>
    /// <param name="request">Details about the file to be uploaded.</param>
    /// <response code="200">Returns the SAS upload URL and blob path.</response>
    /// <response code="400">If the file type is not supported or quota is exceeded.</response>
    /// <response code="401">If the user is not authenticated.</response>
    /// <response code="403">If the user does not own the print or does not have a Pro subscription.</response>
    /// <response code="404">If the print does not exist.</response>
    [DeviceAccess(DeviceScopes.FilesWrite)]
    [HttpPost("{id}/files/upload-url")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<GetUploadUrlResponse>> GetFileUploadUrl(
        long id, [FromBody] GetUploadUrlRequest request)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        try
        {
            var result = await fileAttachmentService.GetUploadUrlAsync(id, userId.Value, request);
            return Ok(result);
        }
        catch (NotFoundException) { return NotFound(); }
        catch (ForbiddenException) { return Forbid(); }
        catch (BadRequestException ex) { return BadRequest(ex.Message); }
    }

    /// <summary>
    /// Confirms that a file has been uploaded to blob storage and records it as an attachment on the print.
    /// Pro subscription required.
    /// </summary>
    /// <param name="id">The ID of the print the file was uploaded for.</param>
    /// <param name="request">The blob path and file metadata returned from the upload-url step.</param>
    /// <response code="200">Returns the created PrintAttachment details.</response>
    /// <response code="400">
    /// If the blob path is not one upload-url issued for this print, the file name's type does not
    /// match it, it is already attached, nothing was uploaded to it, or the uploaded file breaks the
    /// per-file size, per-print count or storage quota (the blob is then deleted). The size recorded
    /// is the uploaded blob's own length, not the request's sizeBytes.
    /// </response>
    /// <response code="401">If the user is not authenticated.</response>
    /// <response code="403">If the user does not own the print or does not have a Pro subscription.</response>
    /// <response code="404">If the print does not exist.</response>
    [DeviceAccess(DeviceScopes.FilesWrite)]
    [HttpPost("{id}/files/confirm")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrintAttachmentDto>> ConfirmFileUpload(
        long id, [FromBody] ConfirmUploadRequest request)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        try
        {
            var result = await fileAttachmentService.ConfirmUploadAsync(id, userId.Value, request);
            telemetry.TrackEvent("PrintFileUploaded", new Dictionary<string, string>
            {
                // Lower-cased so ".GCODE" and ".gcode" chart as one series.
                ["extension"] = Path.GetExtension(request.FileName ?? string.Empty).ToLowerInvariant(),
                // The stored blob's length, not the client's declared figure.
                ["sizeBytes"] = result.SizeBytes.ToString(CultureInfo.InvariantCulture),
            });
            return Ok(result);
        }
        catch (NotFoundException) { return NotFound(); }
        catch (ForbiddenException) { return Forbid(); }
        catch (BadRequestException ex) { return BadRequest(ex.Message); }
    }

    /// <summary>
    /// Returns all file attachments for a print.
    /// Anonymous access is permitted for public prints; private prints require the owner to be authenticated.
    /// </summary>
    /// <param name="id">The ID of the print whose attachments to retrieve.</param>
    /// <response code="200">Returns the list of file attachments (may be empty).</response>
    /// <response code="403">If the print is private and the requesting user is not the owner.</response>
    /// <response code="404">If the print does not exist.</response>
    [DeviceAccess(DeviceScopes.PrintsRead)]
    [HttpGet("{id}/files")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IEnumerable<PrintAttachmentDto>>> GetFiles(long id)
    {
        // Load minimal print data needed to check visibility — mirrors the GetImage pattern.
        var printData = await context.Prints
            .Where(p => p.Id == id)
            .Select(p => new { p.ViewStatus, p.Printer.WorkspaceId })
            .AsNoTracking()
            .SingleOrDefaultAsync();

        if (printData == null)
        {
            return NotFound();
        }

        if (printData.ViewStatus == Print.PrintViewStatus.Private && !await IsMemberOfAsync(printData.WorkspaceId))
        {
            return Forbid();
        }

        var files = await fileAttachmentService.GetFilesAsync(id);
        return Ok(files);
    }

    /// <summary>
    /// Generates a time-limited SAS download URL for a file attachment.
    /// Anonymous access is permitted when the print has file downloads enabled; otherwise the owner must be authenticated.
    /// </summary>
    /// <param name="id">The ID of the print the file is attached to.</param>
    /// <param name="fileId">The ID of the attachment to download.</param>
    /// <response code="200">Returns the download URL and its expiry time.</response>
    /// <response code="403">If file downloads are not enabled for this print and the user is not the owner.</response>
    /// <response code="404">If the print or attachment does not exist.</response>
    [HttpGet("{id}/files/{fileId}/download-url")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<GetDownloadUrlResponse>> GetFileDownloadUrl(long id, long fileId)
    {
        var userId = User.GetUserId(); // null if anonymous — that's ok

        try
        {
            var result = await fileAttachmentService.GetDownloadUrlAsync(id, fileId, userId);
            return Ok(result);
        }
        catch (NotFoundException) { return NotFound(); }
        catch (ForbiddenException) { return Forbid(); }
    }

    /// <summary>
    /// Deletes a file attachment from a print. Only the owner of the attachment may delete it.
    /// </summary>
    /// <param name="id">The ID of the print the file is attached to.</param>
    /// <param name="fileId">The ID of the attachment to delete.</param>
    /// <response code="200">If the file was deleted successfully.</response>
    /// <response code="401">If the user is not authenticated.</response>
    /// <response code="403">If the user does not own the file attachment.</response>
    /// <response code="404">If the print or attachment does not exist.</response>
    [HttpDelete("{id}/files/{fileId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteFile(long id, long fileId)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        try
        {
            await fileAttachmentService.DeleteFileAsync(id, fileId, userId.Value);
            return Ok();
        }
        catch (NotFoundException) { return NotFound(); }
        catch (ForbiddenException) { return Forbid(); }
    }

    /// <summary>Whether the signed-in caller belongs to the workspace; false for a visitor.</summary>
    private async Task<bool> IsMemberOfAsync(long? workspaceId) =>
        await workspaceContext.GetCallerAsync(HttpContext.RequestAborted) is { } caller && caller.IsMember(workspaceId);

    /// <summary>
    /// Helper method to  check if the current user can view print
    /// </summary>
    /// <param name="print"></param>
    /// <returns></returns>

    private async Task<bool> CanViewPrint(Print print)
    {
        var authorizationResult = await authorizationService
                        .AuthorizeAsync(User, print, "ViewPrint");

        return authorizationResult.Succeeded;

    }

    private bool PrintExists(long id)
    {
        return context.Prints.Any(e => e.Id == id);
    }

    /// <summary>
    /// Generates a unique cache key for print summary queries based on user and query parameters.
    /// </summary>
    private string GenerateCacheKey(long userId, long? currentUserId, string version,
                                    PagedRequest pagingRequest, string? searchText,
                                    IEnumerable<long> filterByPrinterIds,
                                    IEnumerable<Guid> filterByFilamentIds,
                                    SortRequest<PrintSummarySortColumn> sortRequest,
                                    IReadOnlyCollection<Print.PrintStatus> statuses,
                                    IReadOnlyCollection<Guid> projectIds,
                                    DateTimeOffset? fromDate,
                                    DateTimeOffset? toDate)
    {
        var printerIds = filterByPrinterIds?.Any() == true
            ? string.Join(",", filterByPrinterIds.OrderBy(x => x))
            : "none";

        var filamentIds = filterByFilamentIds?.Any() == true
            ? string.Join(",", filterByFilamentIds.OrderBy(x => x))
            : "none";

        var viewerKey = currentUserId.HasValue ? currentUserId.Value.ToString() : "anon";

        // EVERY filter must reach the key. This action is [AllowAnonymous] and serves public
        // profiles, so a filter that is applied to the query but omitted from the key lets one
        // request's result be served to a different request — a July query returning June's
        // rows, cross-viewer. Collections are sorted so ?a=1&a=2 and ?a=2&a=1 share an entry,
        // and "none" keeps an empty collection from rendering as "" and colliding with a value.
        var statusKey = statuses?.Count > 0
            ? string.Join(",", statuses.Select(s => s.ToString()).OrderBy(x => x, StringComparer.Ordinal))
            : "none";

        var projectKey = projectIds?.Count > 0
            ? string.Join(",", projectIds.OrderBy(x => x))
            : "none";

        // Round-trip format: two instants differing by a tick must produce different keys.
        var fromKey = fromDate?.ToUniversalTime().ToString("O") ?? "none";
        var toKey = toDate?.ToUniversalTime().ToString("O") ?? "none";

        return $"{PRINT_SUMMARY_CACHE_PREFIX}{userId}_viewer{viewerKey}_v{version}_" +
               $"p{pagingRequest.PageNumber}_s{pagingRequest.PageSize}_" +
               $"q{searchText ?? "none"}_" +
               $"pr{printerIds}_" +
               $"fl{filamentIds}_" +
               $"st{sortRequest?.SortColumn}_{sortRequest?.SortDirection}_" +
               $"fs{statusKey}_" +
               $"fp{projectKey}_" +
               $"df{fromKey}_dt{toKey}";
    }

    // EstimateCacheSize is gone: HybridCache charges the entry's real serialized byte length
    // against the shared budget, so the "~2KB per item" guess is both unnecessary and less
    // accurate than what replaces it. See PrintLogApi.Caching.CacheBudget.

    /// <summary>A bridge's job for a printer another bridge watches (printlog-bridge#103): logged, and counted on the bridge.</summary>
    private void TrackSharedJob(long grantId, BridgePrintDecision decision, string what)
    {
        if (decision.Shared)
        {
            telemetry.TrackEvent("BridgeSharedJob", new Dictionary<string, string>
            {
                ["GrantId"] = grantId.ToString(CultureInfo.InvariantCulture),
                ["Event"] = what,
                ["SamePrint"] = (decision.Verdict == BridgePrintVerdict.UsePrint).ToString(),
            });
        }
    }
}
