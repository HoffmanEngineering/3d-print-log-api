using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Services;
using PrintLogApi.Workspaces;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 8: printers belong to a workspace. Lists and creates use the active workspace, single
/// printers are reached through membership, and writes need the role's permission (spec section
/// 5). Phase 0 keeps today's status codes: a printer the caller may not touch is still a 403.
/// </summary>
public class PrinterWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostPrinter_SetsActiveWorkspaceId()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);

        var inShared = await PostPrinterAsync(owner, shared);
        var inPersonal = await PostPrinterAsync(owner, workspaceId: null);

        Assert.Equal(shared, await WorkspaceOfAsync(inShared));
        Assert.Equal(owner.PersonalWorkspaceId, await WorkspaceOfAsync(inPersonal));
    }

    [Fact]
    public async Task PostPrinter_AsMemberInSharedWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));

        var response = await _kit.SendAsync(member, HttpMethod.Post, "/api/Printers", NewPrinter("Not mine to add"), shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetPrinterSummary_ListsOnlyActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);

        var personalIds = await SummaryIdsAsync(owner, workspaceId: null);
        var sharedIds = await SummaryIdsAsync(owner, shared);

        Assert.Equal([personalPrinter], personalIds);
        Assert.Equal([sharedPrinter], sharedIds);
    }

    [Fact]
    public async Task GetPrinterSummary_ShowsTheWorkspacesPrintersToEveryMember()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var printer = await SeedPrinterAsync(owner, shared);

        Assert.Equal([printer], await SummaryIdsAsync(viewer, shared));
    }

    [Fact]
    public async Task GetPrinter_AsViewerInSharedWorkspace_IsAllowed()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var printer = await SeedPrinterAsync(owner, shared);

        var response = await _kit.SendAsync(viewer, HttpMethod.Get, $"/api/Printers/{printer}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PutPrinter_AsViewerInSharedWorkspace_IsRefusedWithTodaysStatus()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var printer = await SeedPrinterAsync(owner, shared);

        var body = NewPrinter("Renamed by a viewer");
        body.Id = printer;
        var response = await _kit.SendAsync(viewer, HttpMethod.Put, $"/api/Printers/{printer}", body, shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotEqual("Renamed by a viewer", await _kit.WithDbAsync(db => db.Printers.Where(p => p.Id == printer).Select(p => p.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task PutPrinter_AsAdminInSharedWorkspace_Saves()
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin));
        var printer = await SeedPrinterAsync(owner, shared);

        var body = NewPrinter("Renamed by an admin");
        body.Id = printer;
        var response = await _kit.SendAsync(admin, HttpMethod.Put, $"/api/Printers/{printer}", body, shared);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Renamed by an admin", await _kit.WithDbAsync(db => db.Printers.Where(p => p.Id == printer).Select(p => p.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task DeletePrinter_AsMemberInSharedWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);

        var response = await _kit.SendAsync(member, HttpMethod.Delete, $"/api/Printers/{printer}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(await _kit.WithDbAsync(db => db.Printers.AnyAsync(p => p.Id == printer, Ct)));
    }

    [Fact]
    public async Task LoadedSpool_FromAnotherWorkspace_DoesNotCount()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var printer = await SeedPrinterAsync(owner, shared);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);
        await _kit.WithDbAsync(async db =>
        {
            db.PrinterFilament.Add(new PrinterFilament { PrinterId = printer, FilamentId = personalSpool, LoadedDateTime = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        var response = await _kit.SendAsync(owner, HttpMethod.Get, $"/api/Printers/{printer}/filament", workspaceId: shared);
        response.EnsureSuccessStatusCode();

        Assert.Empty((await response.Content.ReadFromJsonAsync<List<PrinterFilamentSummaryDto>>(Ct))!);
    }

    [Fact]
    public async Task Mcp_GetPrinter_InSharedWorkspace_FindsItForAMember()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);

        using var scope = factory.Services.CreateScope();
        var callers = scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>();
        var printers = scope.ServiceProvider.GetRequiredService<IPrinterService>();
        var caller = await callers.ForUserAsync(member.Id, shared, Ct);

        var detail = await printers.GetPrinterForMcp(caller, printer, Ct);
        var list = await printers.ListPrintersForMcp(caller, 1, 50, Ct);

        Assert.Equal(printer, detail.Id);
        Assert.Equal([printer], list.Items.Select(i => i.Id));
    }

    // ---- helpers ----

    private static AddPrinterDTO NewPrinter(string name) => new() { Name = name, Make = "Prusa", Model = "MK4", IsActive = true };

    private async Task<long> PostPrinterAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Post, "/api/Printers", NewPrinter($"Workspace printer {Guid.NewGuid():N}"), workspaceId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PrinterDetailDto>(Ct))!.Id!.Value;
    }

    private Task<long?> WorkspaceOfAsync(long printerId) =>
        _kit.WithDbAsync(db => db.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).SingleAsync(Ct));

    private async Task<List<long>> SummaryIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Printers/summary?pageSize=100", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<PrinterSummarySimpleDto>>(Ct);
        return page!.Items.Select(p => p.Id).ToList();
    }

    private Task<long> SeedPrinterAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var printer = new Printer { Name = $"Seeded {Guid.NewGuid():N}", Make = "Bambu Lab", Model = "P1S", UserId = owner.Id, WorkspaceId = workspaceId, IsActive = true };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    });

    private Task<Guid> SeedSpoolAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var spool = new Filament
        {
            Id = Guid.NewGuid(),
            Brand = "Polymaker",
            DisplayName = "Workspace spool",
            ColorName = "Black",
            MaterialType = "PLA",
            MaterialCategoryNickname = "filament",
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
            Source = Filament.SourceMeasurement.Weight,
            IsActive = true,
            CreatedById = owner.Id,
            UpdatedById = owner.Id,
            WorkspaceId = workspaceId,
        };
        db.Filaments.Add(spool);
        await db.SaveChangesAsync(Ct);
        return spool.Id;
    });
}
