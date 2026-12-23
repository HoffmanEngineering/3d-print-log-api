using System.Linq.Expressions;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// The workspace filters every converted read goes through. There are no global query filters
/// (public pages read across owners), so a query that skips these is unscoped.
/// <c>InWorkspace</c> is for lists in the active workspace; <c>InWorkspaces</c>, with the
/// caller's <see cref="WorkspaceCaller.WorkspaceIds"/>, is for one resource looked up by id,
/// whose permission is then checked against its own workspace. A print belongs to its printer's
/// workspace.
/// </summary>
public static class WorkspaceScoping
{
    public static Expression<Func<Print, bool>> PrintIn(long workspaceId) =>
        p => p.Printer.WorkspaceId == workspaceId;

    public static IQueryable<Print> InWorkspace(this IQueryable<Print> query, long workspaceId) =>
        query.Where(PrintIn(workspaceId));

    public static IQueryable<Print> InWorkspaces(this IQueryable<Print> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(p => p.Printer.WorkspaceId != null && workspaceIds.Contains(p.Printer.WorkspaceId.Value));

    public static IQueryable<Printer> InWorkspace(this IQueryable<Printer> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<Printer> InWorkspaces(this IQueryable<Printer> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<Filament> InWorkspace(this IQueryable<Filament> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<Filament> InWorkspaces(this IQueryable<Filament> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<Project> InWorkspace(this IQueryable<Project> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<Project> InWorkspaces(this IQueryable<Project> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<DeviceGrant> InWorkspace(this IQueryable<DeviceGrant> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<DeviceGrant> InWorkspaces(this IQueryable<DeviceGrant> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<Connection> InWorkspace(this IQueryable<Connection> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<Connection> InWorkspaces(this IQueryable<Connection> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<SpoolmanConnection> InWorkspace(this IQueryable<SpoolmanConnection> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<SpoolmanConnection> InWorkspaces(this IQueryable<SpoolmanConnection> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));

    public static IQueryable<WebhookSubscription> InWorkspace(this IQueryable<WebhookSubscription> query, long workspaceId) =>
        query.Where(x => x.WorkspaceId == workspaceId);

    public static IQueryable<WebhookSubscription> InWorkspaces(this IQueryable<WebhookSubscription> query, IReadOnlyCollection<long> workspaceIds) =>
        query.Where(x => x.WorkspaceId != null && workspaceIds.Contains(x.WorkspaceId.Value));
}
