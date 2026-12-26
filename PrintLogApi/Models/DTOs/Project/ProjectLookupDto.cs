using static PrintLogApi.Models.Project;

namespace PrintLogApi.Models.DTOs.Project;

/// <summary>A project as a picker lists it: enough to recognize it and choose it, and no totals.</summary>
public sealed record ProjectLookupDto(Guid Id, string? Name, string? Reference, ProjectStatus Status);
