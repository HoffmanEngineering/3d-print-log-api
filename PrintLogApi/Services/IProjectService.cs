using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Project;

namespace PrintLogApi.Services;

public interface IProjectService
{
    /// <summary>Paginated list of the caller's projects for the MCP read surface (name/reference search).</summary>
    Task<McpPage<ProjectListItem>> ListProjectsForMcp(
        long userId, int page, int pageSize, string? search, Project.ProjectStatus? status, CancellationToken ct);

    /// <summary>
    /// Creates a project for the MCP write surface. Invalidates the user cache.
    /// <para>
    /// <paramref name="idempotencyKey"/> is OPTIONAL, matching create_material/create_printer:
    /// with a key, a retry carrying the same arguments replays the original project and a key
    /// reused with different arguments is a conflict; without one, every call creates a new
    /// project.
    /// </para>
    /// </summary>
    Task<CreateProjectResult> CreateProjectForMcp(
        long userId, string name, string? reference, string? description, string? url,
        Project.ProjectStatus status, Project.ProjectViewStatus viewStatus,
        DateOnly? startDate, DateOnly? finishDate, string? idempotencyKey,
        CancellationToken ct);

    /// <summary>
    /// Creator-only edit of a project for the MCP write surface. Only supplied fields change;
    /// a missing/foreign project surfaces NotFound. Invalidates the user cache.
    /// </summary>
    Task<ProjectWriteResult> UpdateProjectForMcp(
        long userId, Guid id, string? name, string? reference, string? description, string? url,
        Project.ProjectStatus? status, Project.ProjectViewStatus? viewStatus,
        DateOnly? startDate, DateOnly? finishDate, bool clearStartDate, bool clearFinishDate,
        CancellationToken ct);

    Task<PagedList<ProjectSummaryDto>> GetProjectSummariesAsync(int pageNumber, int pageSize, long userId, string? search = null, Project.ProjectStatus? status = null, string sortBy = "updatedDate");

    /// <summary>
    /// The same projects in the same order as <see cref="GetProjectSummariesAsync"/>, by name only:
    /// it reads none of their prints, which the summaries' totals are worked out from.
    /// </summary>
    Task<PagedList<ProjectLookupDto>> GetProjectLookupAsync(
        PagedRequest paging, long userId, string? search, Project.ProjectStatus? status, string sortBy, CancellationToken cancellationToken);

    Task<Project?> GetProjectByIdAsync(Guid id);

    /// <summary>
    /// The project's own row, untracked, with no images or prints: enough to decide who may change
    /// it. Mapping it to a DTO would report no prints and no images.
    /// </summary>
    Task<Project?> GetProjectForAccessCheckAsync(Guid id);

    /// <summary>
    /// Ids of every project whose view status is <see cref="Project.PubliclyListedViewStatus"/>,
    /// ordered by id. Unpaginated: it feeds the sitemap.
    /// </summary>
    Task<List<Guid>> GetPublicProjectIdsAsync(CancellationToken cancellationToken = default);
    Task<Project> CreateProjectAsync(AddProjectDto dto, long userId);
    Task<Project> UpdateProjectAsync(Guid id, PutProjectDto dto, long userId);
    Task DeleteProjectAsync(Guid id, bool deletePrints, long userId);
    /// <exception cref="Exceptions.InvalidImageException">The file is not a supported image.</exception>
    /// <exception cref="Exceptions.BadRequestException">
    /// The project already has the plan's image cap or more (<see cref="PlanLimits.PlanLimitValues.MaxImages"/>).
    /// </exception>
    Task<ProjectImage> AddImageAsync(Guid projectId, IFormFile file, long userId);
    Task DeleteImageAsync(Guid projectId, int imageId, long userId);
    Task ReorderImagesAsync(Guid projectId, IList<int> orderedImageIds, long userId);
    Task SetDefaultImageAsync(Guid projectId, int imageId, long userId);

    /// <summary>
    /// The blob to serve for a project image (its thumbnail when <paramref name="thumbnail"/> and
    /// it has one), or null when the image does not exist or the caller may not see it: a private
    /// project's images are its owner's only, and look missing to everyone else.
    /// </summary>
    Task<StoredImageRef?> GetImageRefAsync(
        Guid projectId, int imageId, long? userId, bool thumbnail, CancellationToken ct = default);
}
