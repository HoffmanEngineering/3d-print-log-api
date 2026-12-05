using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Hybrid;
using PrintLogApi.Caching;
using PrintLogApi.Extensions;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Services;
using PrintLogApi.Services.Analytics;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Controllers;

/// <summary>
/// Read-only analytics aggregates for the authenticated user.
///
/// The tenant comes from the token and nothing else: there is deliberately no userId
/// parameter, unlike /api/Prints/summary. Filter ids the caller does not own simply match
/// nothing, so the endpoint cannot be used to probe whether another user's printer exists.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AnalyticsController(
    HybridCache cache,
    CachedComputation computation,
    ICacheVersionService cacheVersionService,
    TimeProvider timeProvider,
    IWorkspaceContext workspaceContext) : ControllerBase
{
    // Correctness comes from the per-user cache version, not from this window. The TTL only
    // stops the cache growing without bound.
    private static readonly HybridCacheEntryOptions CacheTtl = new()
    {
        Expiration = TimeSpan.FromMinutes(15),
        LocalCacheExpiration = TimeSpan.FromMinutes(15),
    };

    /// <summary>
    /// Every analytics endpoint validates, caches and authorizes identically. Written once so
    /// a sixth endpoint cannot quietly omit the tenant from its cache key.
    ///
    /// The key includes the tenant, the per-user cache version (bumped by every mutation,
    /// exactly as PrintsController does) and every normalized filter value. A TTL alone
    /// would serve stale analytics right after a user logs a print — the single most
    /// likely moment for them to open this page.
    ///
    /// <para>Validation runs before the lookup, not inside the factory, and must stay there:
    /// only a successful load is cacheable, and a BadRequest is not a <typeparamref name="T"/>.
    /// The factory is reached only once the request is known to be well-formed and
    /// authorized.</para>
    ///
    /// <para>GetOrCreateAsync gives these six endpoints stampede protection: concurrent misses
    /// on one key run the aggregation once. Every analytics query for a user misses at the same
    /// instant — a version bump invalidates all six tabs together — so this is the site where
    /// the old get/compute/set shape was most exposed.</para>
    ///
    /// <para>The analytics service comes from <see cref="CachedComputation"/>'s scope and the
    /// query runs on the token HybridCache supplies, never on the calling action's. Both matter
    /// once one caller's factory serves every caller on the key: the originating request may
    /// abort while the others are still waiting, and its token and its DbContext would take
    /// them down with it. Read CachedComputation before changing either.</para>
    /// </summary>
    private async Task<ActionResult<T>> Cached<T>(
        string name, AnalyticsFilter filter,
        Func<IServiceProvider, long, long, AnalyticsFilter, CancellationToken, Task<T>> load) where T : class
    {
        var userId = User.GetUserId();
        if (!userId.HasValue) return Unauthorized();

        filter ??= new AnalyticsFilter();
        // The injected clock, not the parameterless overload: Normalize()'s clamp ceiling
        // becomes part of the cache key below, so a test running on a substituted clock would
        // otherwise key its entries off the real wall clock and stop being reproducible.
        // PinnedClockAnalyticsTests.Controller_Clamps... fails if this reverts.
        filter.Normalize(timeProvider.GetUtcNow());

        var errors = filter.Validate();
        if (errors.Count > 0) return BadRequest(new { errors });

        var caller = (await workspaceContext.GetCallerAsync(HttpContext.RequestAborted))!;
        var workspaceId = caller.ActiveWorkspaceId;
        // The workspace's version separates workspaces; its id is there too so a key can be read
        // when debugging. The user stays in the key because cost settings are still the caller's
        // own (Phase 0).
        var version = cacheVersionService.WorkspaceAndUserVersion(workspaceId, userId.Value);
        var cacheKey = $"{name}:w{workspaceId}:v{version}:{filter.CacheKey(userId.Value)}";

        return await cache.GetOrCreateAsync(
            cacheKey,
            (userId: userId.Value, workspaceId, filter, load, computation),
            static (state, ct) => state.computation.RunAsync(
                (services, token) => state.load(services, state.userId, state.workspaceId, state.filter, token), ct),
            CacheTtl,
            cancellationToken: HttpContext.RequestAborted);
    }

    /// <summary>
    /// Get headline totals (print count, success rate, filament, print time and cost) and prints by status over time.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">The overview figures for the filtered window.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("overview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<OverviewResponse>> GetOverview(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("overview", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<IAnalyticsService>().GetOverview(userId, workspaceId, f, token));

    /// <summary>
    /// Get print activity over time: print count, print time, material and cost per period, a calendar of print days, streaks, and when prints start.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">The activity series and calendar for the filtered window.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("activity")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<ActivityResponse>> GetActivity(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("activity", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<IActivityAnalyticsService>().GetActivity(userId, workspaceId, f, token));

    /// <summary>
    /// Get per-printer usage, success rate and maintenance for the filtered window, including idle printers.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">One row per printer, with a usage series and maintenance events.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("printers")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<PrintersResponse>> GetPrinters(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("printers", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<IPrinterAnalyticsService>().GetPrinters(userId, workspaceId, f, token));

    /// <summary>
    /// Get material consumption by material type, brand and color, the most-used spools, how long each spool will last, and waste.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">Material usage for the filtered window.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("materials")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<MaterialsResponse>> GetMaterials(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("materials", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<IMaterialAnalyticsService>().GetMaterials(userId, workspaceId, f, token));

    /// <summary>
    /// Get print spending split into filament, electricity and maintenance, grouped by material type and brand, with the cost of failed prints.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">Cost totals, groups and series for the filtered window.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("costs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<CostsResponse>> GetCosts(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("costs", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<ICostAnalyticsService>().GetCosts(userId, workspaceId, f, token));

    /// <summary>
    /// Compare slicer time and material estimates with what prints actually used, by printer, by material and over time.
    /// </summary>
    /// <remarks>
    /// Covers the prints in the active workspace (the X-Workspace header, else your personal
    /// workspace), every member's. Every analytics endpoint takes the same
    /// filter: a half-open <c>fromDate</c>/<c>toDate</c> range (omit both for all time), an IANA
    /// <c>timeZone</c> for bucketing (default UTC), optional <c>printerIds</c>,
    /// <c>filamentIds</c>, <c>projectIds</c> and <c>statuses</c>, a <c>granularity</c>
    /// (Auto, Day, Week or Month) and <c>comparePrevious</c> to add the preceding window of the
    /// same length. Ids outside the workspace match nothing.
    /// </remarks>
    /// <response code="200">Estimate accuracy overall, by printer and over time.</response>
    /// <response code="400">The filter is invalid, for example a one-sided or reversed date range.</response>
    [HttpGet("accuracy")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public Task<ActionResult<AccuracyResponse>> GetAccuracy(
        [FromQuery] AnalyticsFilter filter) =>
        Cached("accuracy", filter, (sp, userId, workspaceId, f, token) =>
            sp.GetRequiredService<IAccuracyAnalyticsService>().GetAccuracy(userId, workspaceId, f, token));
}
