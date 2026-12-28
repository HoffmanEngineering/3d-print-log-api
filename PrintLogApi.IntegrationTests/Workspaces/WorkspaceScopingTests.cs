using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>The query filters every converted read goes through.</summary>
public class WorkspaceScopingTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PrinterInWorkspace_ExcludesOtherWorkspaces()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var a = await SeedAsync(db);
        var b = await SeedAsync(db);

        var inA = await db.Printers.InWorkspace(a.WorkspaceId).Select(p => p.Id).ToListAsync(Ct);
        var inBoth = await db.Printers.InWorkspaces([a.WorkspaceId, b.WorkspaceId]).Select(p => p.Id).ToListAsync(Ct);

        Assert.Equal([a.PrinterId], inA);
        Assert.Equal(new[] { a.PrinterId, b.PrinterId }.Order(), inBoth.Order());
    }

    [Fact]
    public async Task PrintIn_FiltersThroughPrinter()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var a = await SeedAsync(db);
        var b = await SeedAsync(db);

        var viaExpression = await db.Prints.Where(WorkspaceScoping.PrintIn(a.WorkspaceId)).Select(p => p.Id).ToListAsync(Ct);
        var viaExtension = await db.Prints.InWorkspace(b.WorkspaceId).Select(p => p.Id).ToListAsync(Ct);
        var viaList = await db.Prints.InWorkspaces([b.WorkspaceId]).Select(p => p.Id).ToListAsync(Ct);

        Assert.Equal([a.PrintId], viaExpression);
        Assert.Equal([b.PrintId], viaExtension);
        Assert.Equal([b.PrintId], viaList);
    }

    [Fact]
    public async Task FilamentAndProjectInWorkspace_ExcludeOtherWorkspaces()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var a = await SeedAsync(db);
        await SeedAsync(db);

        Assert.Equal([a.FilamentId], await db.Filaments.InWorkspace(a.WorkspaceId).Select(f => f.Id).ToListAsync(Ct));
        Assert.Equal([a.ProjectId], await db.Projects.InWorkspace(a.WorkspaceId).Select(p => p.Id).ToListAsync(Ct));
    }

    /// <summary>
    /// SQLite runs every other test here. <c>ToQueryString</c> compiles through the SQL Server
    /// provider and throws if any part of the filter would need client evaluation.
    /// </summary>
    [Fact]
    public void InWorkspaces_TranslatesOnSqlServer()
    {
        using var context = new PrintLogContext(new DbContextOptionsBuilder<PrintLogContext>()
            .UseSqlServer("Server=unused;Database=unused;Trusted_Connection=True;", sql => sql.UseCompatibilityLevel(PrintLogContext.SqlServerCompatibilityLevel))
            .Options);
        IReadOnlyCollection<long> ids = [1, 2, 3];

        var printers = context.Printers.InWorkspaces(ids).ToQueryString();
        var prints = context.Prints.InWorkspaces(ids).ToQueryString();
        var filaments = context.Filaments.InWorkspaces(ids).ToQueryString();

        Assert.Contains("[WorkspaceId]", printers);
        Assert.Contains("[WorkspaceId]", prints);
        Assert.Contains("JOIN [Printers]", prints);
        Assert.Contains("[WorkspaceId]", filaments);
    }

    private sealed record Seeded(long WorkspaceId, long PrinterId, long PrintId, Guid FilamentId, Guid ProjectId);

    private static async Task<Seeded> SeedAsync(PrintLogContext db)
    {
        var user = new User { OAuthUserId = $"auth0|ws-scope-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        var workspace = PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);

        var printer = new Printer { Name = "Printer", IsActive = true, UserId = user.Id, WorkspaceId = workspace.Id };
        var filament = new Filament
        {
            Id = Guid.NewGuid(),
            DisplayName = "Spool",
            MaterialType = "PLA",
            MaterialCategoryNickname = "filament",
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
            Source = Filament.SourceMeasurement.Weight,
            IsActive = true,
            WorkspaceId = workspace.Id,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Project",
            Status = Project.ProjectStatus.InProgress,
            ViewStatus = Project.ProjectViewStatus.Private,
            WorkspaceId = workspace.Id,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
        db.AddRange(printer, filament, project);
        await db.SaveChangesAsync(Ct);

        var print = new Print
        {
            Title = "Print",
            PrinterId = printer.Id,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            StartDate = DateTimeOffset.UtcNow,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
        db.Prints.Add(print);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        return new Seeded(workspace.Id, printer.Id, print.Id, filament.Id, project.Id);
    }
}
