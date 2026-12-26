using System.Net;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Services;
using PrintLogApi.Workspaces;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 11: a print belongs to its printer's workspace. Lists use the active workspace; a member
/// edits and deletes the prints they created and an Admin any of them; a private print is visible
/// to the members of its workspace (spec sections 4 and 5). Phase 0 keeps today's status codes.
/// </summary>
public class PrintWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostPrint_OnPrinterInActiveWorkspace_Succeeds()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var sharedPrinter = await SeedPrinterAsync(owner, shared);

        var response = await _kit.SendAsync(member, HttpMethod.Post, "/api/Prints", NewPrint(sharedPrinter), shared);

        Assert.True(response.IsSuccessStatusCode, $"POST returned {(int)response.StatusCode}");
        Assert.True(await _kit.WithDbAsync(db => db.Prints.AnyAsync(p => p.PrinterId == sharedPrinter && p.CreatedById == member.Id, Ct)));
    }

    [Fact]
    public async Task PostPrint_AsViewer_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var sharedPrinter = await SeedPrinterAsync(owner, shared);

        var response = await _kit.SendAsync(viewer, HttpMethod.Post, "/api/Prints", NewPrint(sharedPrinter), shared);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await _kit.WithDbAsync(db => db.Prints.AnyAsync(p => p.PrinterId == sharedPrinter, Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinishedEvent_KeepsTheSpoolOnlyWhenItIsInThePrintersWorkspace(bool spoolInWorkspace)
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(member, printer, Print.PrintStatus.Printing);
        // Another member's spool either way: what decides is whose workspace it is in.
        var spool = await _kit.WithDbAsync(async db =>
        {
            var filament = new Filament
            {
                Id = Guid.NewGuid(),
                DisplayName = "Shared spool",
                MaterialType = "PLA",
                MaterialCategoryNickname = "filament",
                MaterialDensityGramPerCubicCm = 1.24,
                DiameterMm = 1.75,
                InitialNominalWeightMg = 1_000_000,
                IsActive = true,
                CreatedById = owner.Id,
                UpdatedById = owner.Id,
                WorkspaceId = spoolInWorkspace ? shared : owner.PersonalWorkspaceId,
            };
            db.Filaments.Add(filament);
            db.PrintFilament.Add(new PrintFilament
            {
                PrintId = print,
                FilamentId = filament.Id,
                Source = PrintFilament.SourceMeasurement.Length,
                EstimatedSource = PrintFilament.SourceMeasurement.Length,
            });
            await db.SaveChangesAsync(Ct);
            var fileName = $"{Guid.NewGuid():N}.gcode";
            await db.Prints.Where(p => p.Id == print).ExecuteUpdateAsync(s => s.SetProperty(p => p.FileName, fileName), Ct);
            return (filament.Id, FileName: fileName);
        });

        using (var scope = factory.Services.CreateScope())
        {
            var finished = await scope.ServiceProvider.GetRequiredService<IPrintEventService>().Finished(new PrintFinishedEvent
            {
                UserId = member.Id,
                PrinterId = printer,
                FileName = spool.FileName,
                Status = Print.PrintStatus.Success,
                ActualLengthInM = 2,
            });
            Assert.Equal(print, finished?.Id);
        }

        var row = await _kit.WithDbAsync(db => db.PrintFilament.AsNoTracking().SingleAsync(pf => pf.PrintId == print, Ct));
        Assert.Equal(2, row.LengthInM);
        Assert.Equal(spoolInWorkspace ? spool.Id : null, row.FilamentId);
    }

    [Theory]
    [InlineData("reorder")]
    [InlineData("delete")]
    public async Task ImageChange_ByAnAdmin_RefreshesTheCreatorsPublicList(string change)
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin), (member, WorkspaceRole.Member));
        var print = await SeedPrintAsync(member, await SeedPrinterAsync(owner, shared), viewStatus: Print.PrintViewStatus.Public);
        var image = await _kit.WithDbAsync(async db =>
        {
            var added = new PrintImage
            {
                PrintId = print,
                File = new Models.File { Id = Guid.NewGuid(), Path = $"printimages/{Guid.NewGuid():N}.jpg", Size = 1, CreatedById = member.Id, UpdatedById = member.Id },
                IsDefault = true,
                ContentType = "image/jpeg",
                CreatedById = member.Id,
                UpdatedById = member.Id,
            };
            db.PrintImages.Add(added);
            await db.SaveChangesAsync(Ct);
            return added.Id;
        });
        // Visitors' lists of the member's prints are cached under the member's own version.
        var versions = factory.Services.GetRequiredService<ICacheVersionService>();
        var before = versions.GetUserCacheVersion(member.Id);

        var response = change == "delete"
            ? await _kit.SendAsync(admin, HttpMethod.Delete, $"/api/Prints/{print}/image/{image}", workspaceId: shared)
            : await _kit.SendAsync(admin, HttpMethod.Put, $"/api/Prints/{print}/images/reorder", new { images = new[] { new { imageId = image, displayOrder = 2 } } }, shared);

        Assert.True(response.IsSuccessStatusCode, $"{change} returned {(int)response.StatusCode}");
        Assert.NotEqual(before, versions.GetUserCacheVersion(member.Id));
    }

    [Fact]
    public async Task PrintSummary_OwnView_ListsActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalPrint = await SeedPrintAsync(owner, await SeedPrinterAsync(owner, owner.PersonalWorkspaceId));
        var sharedPrint = await SeedPrintAsync(owner, await SeedPrinterAsync(owner, shared));

        Assert.Equal([personalPrint], await SummaryIdsAsync(owner, workspaceId: null));
        Assert.Equal([sharedPrint], await SummaryIdsAsync(owner, shared));
        Assert.Equal([sharedPrint], await SummaryIdsAsync(member, shared));
    }

    [Fact]
    public async Task PrintSummary_VisitorView_StillListsTheUsersPublicPrints()
    {
        var owner = await _kit.NewUserAsync();
        var visitor = await _kit.NewUserAsync();
        var printer = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var publicPrint = await SeedPrintAsync(owner, printer, viewStatus: Print.PrintViewStatus.Public);
        await SeedPrintAsync(owner, printer);

        var response = await _kit.SendAsync(visitor, HttpMethod.Get, $"/api/Prints/summary?userId={owner.Id}&pageSize=50");
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<PrintSummaryDTO>>(Ct);

        Assert.Equal([publicPrint], page!.Items.Select(p => p.Id));
    }

    [Fact]
    public async Task PutPrint_AsMemberOnAnotherMembersPrint_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(owner, printer);

        var response = await _kit.SendAsync(member, HttpMethod.Put, $"/api/Prints/{print}/status/{(int)Print.PrintStatus.Failed}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PutPrint_AsAdmin_OnAnyPrint_Succeeds()
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin), (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(member, printer);

        var put = await _kit.SendAsync(admin, HttpMethod.Put, $"/api/Prints/{print}", PutBody(print, printer, "By an admin"), shared);
        var patch = await _kit.SendAsync(admin, HttpMethod.Patch, $"/api/Prints/{print}", new PatchPrintDto { Notes = "Patched by an admin" }, shared);

        Assert.True(put.IsSuccessStatusCode, $"PUT returned {(int)put.StatusCode}");
        Assert.True(patch.IsSuccessStatusCode, $"PATCH returned {(int)patch.StatusCode}");
        var saved = await _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == print).Select(p => new { p.Title, p.Notes }).SingleAsync(Ct));
        Assert.Equal("By an admin", saved.Title);
        Assert.Equal("Patched by an admin", saved.Notes);
    }

    [Fact]
    public async Task PutPrint_MovingToAPrinterInAnotherWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(owner, personalPrinter);

        var response = await _kit.SendAsync(owner, HttpMethod.Put, $"/api/Prints/{print}", PutBody(print, sharedPrinter, "Moved"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(personalPrinter, await _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == print).Select(p => p.PrinterId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task DeletePrint_AsMemberOnAnotherMembersPrint_IsRefused_AndAsAdmin_Succeeds()
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin), (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(owner, printer);

        var asMember = await _kit.SendAsync(member, HttpMethod.Delete, $"/api/Prints/{print}", workspaceId: shared);
        Assert.Equal(HttpStatusCode.Forbidden, asMember.StatusCode);

        var asAdmin = await _kit.SendAsync(admin, HttpMethod.Delete, $"/api/Prints/{print}", workspaceId: shared);
        Assert.Equal(HttpStatusCode.OK, asAdmin.StatusCode);
        Assert.False(await _kit.WithDbAsync(db => db.Prints.AnyAsync(p => p.Id == print, Ct)));
    }

    [Fact]
    public async Task ClaimablePrints_OnlyFromActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var ownersPersonalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedPrinting = await SeedPrintAsync(owner, sharedPrinter, status: Print.PrintStatus.Printing);
        await SeedPrintAsync(owner, ownersPersonalPrinter, status: Print.PrintStatus.Printing);

        Assert.Equal([sharedPrinting], await ClaimableIdsAsync(member, sharedPrinter, shared));
        Assert.Empty(await ClaimableIdsAsync(owner, ownersPersonalPrinter, shared));
    }

    [Fact]
    public async Task GroupedFeed_ScopedToActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        await SeedPrintAsync(owner, await SeedPrinterAsync(owner, owner.PersonalWorkspaceId));
        var sharedPrint = await SeedPrintAsync(owner, await SeedPrinterAsync(owner, shared));

        var response = await _kit.SendAsync(member, HttpMethod.Get, "/api/Prints/grouped?pageSize=50", workspaceId: shared);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<GroupedFeedItemDto>>(Ct);

        Assert.Equal([sharedPrint], page!.Items.Select(i => i.Print!.Id));
    }

    [Fact]
    public async Task PrivatePrint_VisibleToWorkspaceMember()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var outsider = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var print = await SeedPrintAsync(owner, await SeedPrinterAsync(owner, shared));

        var asViewer = await _kit.SendAsync(viewer, HttpMethod.Get, $"/api/Prints/{print}", workspaceId: shared);
        var asOutsider = await _kit.SendAsync(outsider, HttpMethod.Get, $"/api/Prints/{print}");

        Assert.Equal(HttpStatusCode.OK, asViewer.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asOutsider.StatusCode);
    }

    [Fact]
    public async Task LegacyPrintOnAnotherUsersPrinter_FollowsPrinter()
    {
        // Task 1 found no such row in production; a print belongs to its printer's workspace, so
        // one made on another user's printer is that user's, not its creator's.
        var printerOwner = await _kit.NewUserAsync();
        var creator = await _kit.NewUserAsync();
        var printer = await SeedPrinterAsync(printerOwner, printerOwner.PersonalWorkspaceId);
        var print = await SeedPrintAsync(creator, printer);

        Assert.Contains(print, await SummaryIdsAsync(printerOwner, workspaceId: null));
        Assert.DoesNotContain(print, await SummaryIdsAsync(creator, workspaceId: null));

        var byCreator = await _kit.SendAsync(creator, HttpMethod.Put, $"/api/Prints/{print}/status/{(int)Print.PrintStatus.Failed}");
        var byOwner = await _kit.SendAsync(printerOwner, HttpMethod.Put, $"/api/Prints/{print}/status/{(int)Print.PrintStatus.Failed}");

        Assert.Equal(HttpStatusCode.Forbidden, byCreator.StatusCode);
        Assert.True(byOwner.IsSuccessStatusCode, $"status change returned {(int)byOwner.StatusCode}");
    }

    [Fact]
    public async Task McpSearchPrints_ListsTheActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        await SeedPrintAsync(member, await SeedPrinterAsync(member, member.PersonalWorkspaceId));
        var sharedPrint = await SeedPrintAsync(owner, await SeedPrinterAsync(owner, shared));

        using var scope = factory.Services.CreateScope();
        var callers = scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>();
        var prints = scope.ServiceProvider.GetRequiredService<PrintLogApi.Services.IPrintService>();
        var page = await prints.SearchOwnPrintsForMcp(await callers.ForUserAsync(member.Id, shared, Ct), 1, 25, null, null, null, null, null, null, Ct);

        Assert.Equal([sharedPrint], page.Items.Select(i => i.Id));
    }

    // ---- helpers ----

    private static AddPrintDTO NewPrint(long printerId) => new()
    {
        Title = "Workspace print",
        PrinterId = printerId,
        Status = Print.PrintStatus.Success,
        ViewStatus = Print.PrintViewStatus.Private,
        FilamentUsage = [],
    };

    private static PutPrintDetailDto PutBody(long id, long printerId, string title) => new()
    {
        Id = id,
        Title = title,
        PrinterId = printerId,
        Status = Print.PrintStatus.Success,
        ViewStatus = Print.PrintViewStatus.Private,
        FilamentUsage = [],
    };

    private async Task<List<long>> SummaryIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Prints/summary?pageSize=50", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<PrintSummaryDTO>>(Ct);
        return page!.Items.Select(p => p.Id).ToList();
    }

    private async Task<List<long>> ClaimableIdsAsync(TestUser user, long printerId, long workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, $"/api/Prints/claimable?printerId={printerId}", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var items = await response.Content.ReadFromJsonAsync<List<ClaimablePrintDto>>(Ct);
        return items!.Select(i => i.Id).ToList();
    }

    private Task<long> SeedPrinterAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var printer = new Printer { Name = $"Seeded {Guid.NewGuid():N}", Make = "Bambu Lab", Model = "P1S", UserId = owner.Id, WorkspaceId = workspaceId, IsActive = true };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    });

    private Task<long> SeedPrintAsync(
        TestUser creator, long printerId,
        Print.PrintStatus status = Print.PrintStatus.Success,
        Print.PrintViewStatus viewStatus = Print.PrintViewStatus.Private) => _kit.WithDbAsync(async db =>
    {
        var print = new Print
        {
            Title = "Seeded print",
            PrinterId = printerId,
            Status = status,
            ViewStatus = viewStatus,
            StartDate = DateTimeOffset.UtcNow.AddHours(-1),
            CreatedById = creator.Id,
            UpdatedById = creator.Id,
        };
        db.Prints.Add(print);
        await db.SaveChangesAsync(Ct);
        return print.Id;
    });
}
