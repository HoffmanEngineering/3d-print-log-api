using System.Globalization;
using Microsoft.ApplicationInsights;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Extensions;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// What one catch-up run filled in, and how many owned rows still have no workspace afterwards
/// (rows that lists, sync, webhooks and usage cannot see until they get one).
/// </summary>
public sealed record WorkspaceCatchUpResult(int Workspaces, int Rows, int Unassigned);

/// <summary>
/// Repeats the AddWorkspaces backfill after a deploy. The previous app version keeps writing
/// while the migration runs and knows nothing of workspaces, so its users and rows arrive with
/// no personal workspace and a null <c>WorkspaceId</c>. One run before the app serves requests
/// (hosted services registered in <c>Startup</c> start before the server), one more ten minutes
/// later for the old instance's last requests. Each statement touches only what is still
/// missing, so a run with nothing to do changes nothing. Outside Production the app migrates
/// itself in <c>Startup.Configure</c>, after hosted services start, and no previous release is
/// writing: the first run is skipped there, since it would only retry against a database that
/// may not exist yet and delay startup.
/// </summary>
public sealed class WorkspaceCatchUpService(
    IServiceScopeFactory scopes,
    TelemetryClient telemetry,
    IHostEnvironment environment,
    ILogger<WorkspaceCatchUpService> logger) : IHostedService, IDisposable
{
    private static readonly TimeSpan SecondRunDelay = TimeSpan.FromMinutes(10);
    // An unreachable database must not hold up startup: the second run tries again.
    private static readonly TimeSpan FirstRunLimit = TimeSpan.FromSeconds(60);
    private const int UserBatchSize = 500;

    private readonly CancellationTokenSource _stopping = new();
    private Task? _secondRun;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment.IsProduction())
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            limit.CancelAfter(FirstRunLimit);
            await RunLoggedAsync(limit.Token);
        }

        _secondRun = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SecondRunDelay, _stopping.Token);
                await RunLoggedAsync(_stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }, CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        if (_secondRun is not null)
        {
            await _secondRun.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Dispose() => _stopping.Dispose();

    public async Task<WorkspaceCatchUpResult> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();

        var workspaces = await CreateMissingPersonalWorkspacesAsync(db, ct);
        var rows = await FillWorkspaceIdsAsync(db, ct);
        var unassigned = await CountUnassignedAsync(db, ct);

        var result = new WorkspaceCatchUpResult(workspaces, rows, unassigned);
        logger.LogInformation("Workspace catch-up created {Workspaces} personal workspaces and filled {Rows} rows", workspaces, rows);
        if (unassigned > 0)
        {
            logger.LogWarning("Workspace catch-up left {Unassigned} owned rows without a workspace", unassigned);
        }

        telemetry.TrackEvent("WorkspaceCatchUp", new Dictionary<string, string>
        {
            ["Workspaces"] = workspaces.ToString(CultureInfo.InvariantCulture),
            ["Rows"] = rows.ToString(CultureInfo.InvariantCulture),
            ["Unassigned"] = unassigned.ToString(CultureInfo.InvariantCulture),
        });
        return result;
    }

    private async Task RunLoggedAsync(CancellationToken ct)
    {
        try
        {
            await RunOnceAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            logger.LogError(ex, "Workspace catch-up failed");
        }
    }

    private static async Task<int> CreateMissingPersonalWorkspacesAsync(PrintLogContext db, CancellationToken ct)
    {
        var created = 0;
        while (true)
        {
            var missing = await db.Users
                .Where(u => !db.Workspaces.Any(w => w.Kind == WorkspaceKind.Personal && w.CreatedById == u.Id))
                .OrderBy(u => u.Id)
                .Select(u => new { u.Id, u.DisplayName, u.LastSpoolNumber })
                .Take(UserBatchSize)
                .ToListAsync(ct);
            if (missing.Count == 0)
            {
                return created;
            }

            foreach (var user in missing)
            {
                var workspace = PersonalWorkspaces.NewWorkspace(user.DisplayName, user.LastSpoolNumber);
                workspace.CreatedById = user.Id;
                db.Workspaces.Add(workspace);
                db.Memberships.Add(PersonalWorkspaces.NewOwnerMembership(workspace, user.Id));
            }

            try
            {
                await db.SaveChangesAsync(ct);
                created += missing.Count;
            }
            catch (DbUpdateException ex) when (UniqueConstraintViolation.IsUniqueViolation(ex))
            {
                // A sign-up or a save created one of these meanwhile. One at a time instead.
                db.ChangeTracker.Clear();
                foreach (var user in missing)
                {
                    if (await PersonalWorkspaces.FindAsync(db, user.Id, ct) is null)
                    {
                        await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, ct);
                        created++;
                    }
                }
            }

            db.ChangeTracker.Clear();
        }
    }

    private async Task<int> FillWorkspaceIdsAsync(PrintLogContext db, CancellationToken ct)
    {
        var personal = db.Workspaces.Where(w => w.Kind == WorkspaceKind.Personal);
        var rows = 0;

        rows += await FillAsync("Printers", () => db.Printers
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.UserId).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        // A spool the previous release numbered from the user's counter can carry a number the
        // personal workspace already holds. Filled as is, it would violate the
        // (WorkspaceId, SpoolNumber) index and fail the statement for every user's spools. It
        // loses the number instead, and NumberUnnumberedSpoolsAsync gives it the next one on the
        // first lookup by number. `o.WorkspaceId != null` keeps EF's null semantics from
        // matching two unassigned rows to each other.
        var renumbered = await FillAsync("Filaments (numbers already taken)", () => db.Filaments
            .Where(x => x.WorkspaceId == null && x.SpoolNumber != null && db.Filaments.Any(o =>
                o.WorkspaceId != null && o.SpoolNumber == x.SpoolNumber &&
                o.WorkspaceId == personal.Where(w => w.CreatedById == x.CreatedById).Select(w => (long?)w.Id).FirstOrDefault()))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SpoolNumber, (int?)null), ct), ct);
        if (renumbered > 0)
        {
            logger.LogWarning("Workspace catch-up cleared {Count} spool numbers already taken in their personal workspace", renumbered);
        }

        rows += await FillAsync("Filaments", () => db.Filaments
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.CreatedById))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.CreatedById).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        rows += await FillAsync("Projects", () => db.Projects
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.CreatedById))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.CreatedById).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        rows += await FillAsync("DeviceGrants", () => db.DeviceGrants
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.UserId).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        rows += await FillAsync("Connections", () => db.Connections
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.UserId).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        rows += await FillAsync("SpoolmanConnections", () => db.SpoolmanConnections
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.UserId).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);
        rows += await FillAsync("WebhookSubscriptions", () => db.WebhookSubscriptions
            .Where(x => x.WorkspaceId == null && personal.Any(w => w.CreatedById == x.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, x => personal.Where(w => w.CreatedById == x.UserId).Select(w => (long?)w.Id).FirstOrDefault()), ct), ct);

        return rows;
    }

    /// <summary>
    /// Owned rows still without a workspace. UserApiKeys are left out: a null WorkspaceId is a
    /// user key. -1 when the counts themselves fail, so a broken database still reads as a
    /// problem.
    /// </summary>
    private async Task<int> CountUnassignedAsync(PrintLogContext db, CancellationToken ct)
    {
        try
        {
            return await db.Printers.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.Filaments.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.Projects.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.DeviceGrants.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.Connections.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.SpoolmanConnections.CountAsync(x => x.WorkspaceId == null, ct)
                + await db.WebhookSubscriptions.CountAsync(x => x.WorkspaceId == null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Workspace catch-up could not count unassigned rows");
            return -1;
        }
    }

    /// <summary>
    /// One table's statement. A failure (a unique-index collision, a timeout on a busy database)
    /// is logged and reported, and the remaining tables are still filled: one bad table must not
    /// leave the others' rows without a workspace until the next run.
    /// </summary>
    private async Task<int> FillAsync(string table, Func<Task<int>> fill, CancellationToken ct)
    {
        try
        {
            return await fill();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Workspace catch-up could not fill {Table}", table);
            telemetry.TrackException(ex, new Dictionary<string, string> { ["Operation"] = "WorkspaceCatchUp", ["Table"] = table });
            return 0;
        }
    }
}
