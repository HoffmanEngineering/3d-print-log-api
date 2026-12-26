using PrintLogApi.Enums;
using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.SortEnums;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

public interface IFilamentService
{
    /// <summary>
    /// Adds a spool to the caller's active workspace, numbered from that workspace's counter.
    /// Throws <see cref="Exceptions.ForbiddenException"/> when the caller's role there cannot
    /// create spools.
    /// </summary>
    Task<Filament> AddFilament(AddFilamentDto filament, WorkspaceCaller caller);

    /// <summary>
    /// Signs the default-image thumbnail URL on a materialized page of summaries.
    /// Explicit and post-materialization on purpose: signing must never be an AutoMapper
    /// member mapping, because <see cref="FilamentSummaryDto"/> also nests inside the
    /// anonymous print responses.
    /// </summary>
    Task HydrateImageUrlsAsync(IList<FilamentSummaryDto> summaries, CancellationToken ct = default);

    /// <summary>
    /// Signs the full image set on a filament detail response. Same rule as
    /// <see cref="HydrateImageUrlsAsync"/>.
    /// </summary>
    Task HydrateDetailImageUrlsAsync(FilamentDetailDto detail, CancellationToken ct = default);

    /// <summary>
    /// Signs a single just-uploaded image into its response DTO.
    /// </summary>
    Task<FilamentImageDto> HydrateImageDtoAsync(FilamentImage image, CancellationToken ct = default);

    /// <summary>
    /// Read-only, paginated filament inventory of the caller's active workspace for the MCP server. Reuses the
    /// existing remaining-weight expression; results are grams and ordered by display name.
    /// </summary>
    Task<McpPage<MaterialInventoryItem>> GetMaterialInventoryForMcp(
        WorkspaceCaller caller, int page, int pageSize, string? material, string? color,
        bool includeInactive, CancellationToken ct);

    /// <summary>
    /// Finds the caller's active spools matching a material and/or color, grouped by their exact
    /// (MaterialType, ColorName) pair. Replaces the old sufficiency check, which summed
    /// incompatible materials (PLA + PLA-CF) and colors (Light Blue + Navy) into a single
    /// boolean and so could report a print as printable when it was not.
    /// </summary>
    Task<FindMaterialResult> FindMaterialForMcp(
        WorkspaceCaller caller, string? material, string? color, double? requiredGrams, CancellationToken ct);

    /// <summary>
    /// Remaining weight (grams) for one of the caller's materials, using the same remaining
    /// expression as <see cref="GetMaterialInventoryForMcp"/>. Returns null when the material has no
    /// nominal weight (not tracked, #230) or is in none of the caller's workspaces.
    /// </summary>
    Task<double?> GetRemainingGramsForMcp(WorkspaceCaller caller, Guid materialId, CancellationToken ct);

    /// <summary>
    /// Full detail for ONE material in any of the caller's workspaces. Foreign or missing ids
    /// surface NotFound identically, so this is never an existence oracle.
    /// </summary>
    Task<MaterialDetail> GetOwnMaterialDetailForMcp(WorkspaceCaller caller, Guid materialId, CancellationToken ct);

    /// <summary>
    /// Creates a material for the MCP write surface. The category must exist (no silent fallback
    /// to the default), density must be positive, and diameter is required for diameter-tracking
    /// categories. Reuses the existing measurement-fill logic. Invalidates the user cache.
    /// <para>
    /// <paramref name="idempotencyKey"/> is OPTIONAL: with a key, a retry carrying the same
    /// arguments replays the original material and a key reused with different arguments is a
    /// conflict; without one, every call creates a new material.
    /// </para>
    /// </summary>
    Task<CreateMaterialResult> CreateMaterialForMcp(
        WorkspaceCaller caller, MaterialAttributesInput input, string? idempotencyKey, CancellationToken ct);

    /// <summary>
    /// Edits one of the caller's own materials through a dedicated ownership-scoped path.
    /// <para>
    /// Deliberately NOT <see cref="UpdateFilament"/>: that method loads via GetFilamentById with
    /// no creator filter (a cross-user edit hole) and never invalidates the cache. Foreign or
    /// missing ids surface NotFound. Only fields present in <paramref name="input"/> change;
    /// fields named in <paramref name="clear"/> are nulled. Everything is validated before any
    /// mutation reaches the database, so a rejected edit leaves the material untouched.
    /// </para>
    /// </summary>
    Task<MaterialDetail> UpdateOwnMaterialForMcp(
        WorkspaceCaller caller, Guid materialId, MaterialAttributesInput input, ISet<string> clear, CancellationToken ct);

    /// <summary>
    /// Applies a signed adjustment to a material's remaining amount, expressed in the caller's
    /// source unit (Weight g / Length mm / Volume ml) and converted to the weight the inventory
    /// accounting uses. Rejects a result that would go below zero or above the material's original
    /// capacity. Before/after remaining are returned in grams (the canonical inventory unit).
    /// </summary>
    Task<MaterialWriteResult> AdjustMaterialRemainingForMcp(
        WorkspaceCaller caller, Guid materialId, McpMeasurementSource source, double delta, string? notes,
        CancellationToken ct);

    /// <summary>
    /// Activates or retires one of the caller's materials. Foreign/missing materials surface
    /// NotFound. Invalidates the user cache.
    /// </summary>
    Task<MaterialInventoryItem> SetMaterialActiveForMcp(WorkspaceCaller caller, Guid materialId, bool isActive, CancellationToken ct);

    /// <summary>
    /// Whether the caller may link this spool to a print or a printer in
    /// <paramref name="workspaceId"/> (the printer's workspace): the spool must be in that
    /// workspace and the caller's role there must allow <see cref="WorkspaceAction.UseSpool"/>.
    /// </summary>
    Task<bool> CanUseFilament(WorkspaceCaller caller, long? workspaceId, Guid filamentId);

    /// <summary><see cref="CanUseFilament"/> for every id; true for none.</summary>
    Task<bool> CanUseAllFilaments(WorkspaceCaller caller, long? workspaceId, IReadOnlyCollection<Guid> filamentIds);
    Task DeleteFilament(Guid filamentId);
    bool FilamentExists(Guid id);
    Task<string[]> GetFilamentBrands(long workspaceId);
    Task<Filament?> GetFilamentById(Guid id);

    /// <summary>
    /// The spool with its adjustments and tags, untracked and WITHOUT the prints that used it, for
    /// showing its detail. Mapped to a <see cref="FilamentDetailDto"/> its remaining weight, used
    /// weight and print count are wrong until <see cref="HydrateUsageFiguresAsync"/> fills them in.
    /// </summary>
    Task<Filament?> GetFilamentWithoutPrints(Guid id);

    /// <summary>
    /// Sets the figures a detail derives from the spool's prints, added up in SQL. False when the
    /// spool no longer exists.
    /// </summary>
    Task<bool> HydrateUsageFiguresAsync(FilamentDetailDto dto, CancellationToken ct = default);

    /// <summary>
    /// The user's filament carrying this tag UID, in any case and with any separators (#147), or
    /// null when none does. Throws <see cref="Exceptions.BadRequestException"/> when the UID is
    /// not hex bytes. Another user's tag is never returned. Tags stay per creator in Phase 0, so
    /// the spool can be in any workspace: the caller checks it is one the user may read.
    /// </summary>
    Task<Filament?> GetFilamentByTag(long userId, string uid);

    /// <summary>
    /// The workspace's spool with this <see cref="Filament.SpoolNumber"/> (#174), or null when it
    /// has none. Numbers any of the workspace's unnumbered spools first.
    /// </summary>
    Task<Filament?> GetFilamentBySpoolNumber(long workspaceId, int spoolNumber, CancellationToken ct = default);

    /// <summary>
    /// Gives a number to each of the workspace's spools that has none, oldest first. Only a spool
    /// the previous app version created while the #174 migration ran can be unnumbered, so this
    /// normally finds nothing, but the query scans the workspace's filaments (no index serves
    /// <c>SpoolNumber IS NULL</c>). Call it before resolving or listing by number, off any hot
    /// path: the Spoolman inventory runs it on a cache miss only (#195).
    /// </summary>
    Task NumberUnnumberedSpoolsAsync(long workspaceId, CancellationToken ct = default);
    Task<string[]> GetFilamentPurchaseLocations(long workspaceId);
    Task<string[]> GetFilamentStorageLocations(long workspaceId);
    Task<PagedList<FilamentSummaryDto>> GetFilamentSummaryInWorkspace(long workspaceId, SortDirection sortDirection, FilamentSummarySortColumn sortColumn, int pageNumber, int pageSize, string? searchText, string? filterByMaterialCategoryNickname, string? filterByStorageLocation, bool? includeInactive, bool? showFavoritesOnly, bool? showLoadedFilamentOnly, List<ColorPatternType>? colorPatterns = null, List<FilamentFinishType>? finishTypes = null, List<FilamentEffect>? effects = null);
    Task<Filament> UpdateFilament(Guid id, FilamentDetailDto dto, long userId);
}
