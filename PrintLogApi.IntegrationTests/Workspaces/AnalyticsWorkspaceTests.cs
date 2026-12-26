using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 13: analytics cover the active workspace: every member's prints on its printers and the
/// spools in it, and nothing from the caller's other workspaces (spec section 4). Cost settings
/// are still the caller's own in Phase 0.
/// </summary>
public class AnalyticsWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Overview_CountsOnlyActiveWorkspace()
    {
        var (owner, member, shared) = await SeedFarmAsync();

        Assert.Equal(1, (await OverviewAsync(owner, workspaceId: null)).Tiles.PrintCount.Value);
        Assert.Equal(2, (await OverviewAsync(owner, shared)).Tiles.PrintCount.Value);
        Assert.Equal(2, (await OverviewAsync(member, shared)).Tiles.PrintCount.Value);
        Assert.Equal(0, (await OverviewAsync(member, workspaceId: null)).Tiles.PrintCount.Value);
    }

    [Fact]
    public async Task Cost_CountsOnlyActiveWorkspace()
    {
        var (owner, member, shared) = await SeedFarmAsync();

        // 20.00 per kilogram: 100 g on the personal spool; 100 g and 200 g on the shared one.
        Assert.Equal(2.00m, (await CostsAsync(owner, workspaceId: null)).FilamentSpend.Value);
        Assert.Equal(6.00m, (await CostsAsync(owner, shared)).FilamentSpend.Value);
        Assert.Equal(6.00m, (await CostsAsync(member, shared)).FilamentSpend.Value);
    }

    /// <summary>
    /// The previous window has its own, cheaper queries, so it has to follow the same boundary. The
    /// seeded prints started an hour ago: before this window, inside the one before it.
    /// </summary>
    [Fact]
    public async Task ComparePrevious_CountsOnlyActiveWorkspace()
    {
        var (owner, member, shared) = await SeedFarmAsync();
        var to = DateTimeOffset.UtcNow;
        var window = $"&fromDate={to.AddMinutes(-45):yyyy-MM-ddTHH:mm:ssZ}&toDate={to:yyyy-MM-ddTHH:mm:ssZ}&comparePrevious=true";

        Assert.Equal(1, (await OverviewAsync(owner, workspaceId: null, window)).Tiles.PrintCount.Previous);
        Assert.Equal(2, (await OverviewAsync(owner, shared, window)).Tiles.PrintCount.Previous);
        Assert.Equal(2, (await OverviewAsync(member, shared, window)).Tiles.PrintCount.Previous);

        Assert.Equal(2.00m, (await CostsAsync(owner, workspaceId: null, window)).FilamentSpend.Previous);
        Assert.Equal(6.00m, (await CostsAsync(owner, shared, window)).FilamentSpend.Previous);
        Assert.Equal(6.00m, (await CostsAsync(member, shared, window)).FilamentSpend.Previous);
    }

    /// <summary>
    /// The owner has one print on a personal printer; in the shared workspace the owner has one
    /// print and the member one, both on the owner's printer and spool there.
    /// </summary>
    private async Task<(TestUser Owner, TestUser Member, long Shared)> SeedFarmAsync()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));

        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var sharedSpool = await SeedSpoolAsync(owner, shared);

        await SeedPrintAsync(owner, personalPrinter, personalSpool, 100_000);
        await SeedPrintAsync(owner, sharedPrinter, sharedSpool, 100_000);
        await SeedPrintAsync(member, sharedPrinter, sharedSpool, 200_000);
        return (owner, member, shared);
    }

    private async Task<OverviewResponse> OverviewAsync(TestUser user, long? workspaceId, string window = "")
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, $"/api/Analytics/overview?timeZone=UTC{window}", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OverviewResponse>(Ct))!;
    }

    private async Task<CostsResponse> CostsAsync(TestUser user, long? workspaceId, string window = "")
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, $"/api/Analytics/costs?timeZone=UTC{window}", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CostsResponse>(Ct))!;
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
            PurchasePriceValue = "20.00",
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

    private Task<long> SeedPrintAsync(TestUser creator, long printerId, Guid spoolId, int amountMg) => _kit.WithDbAsync(async db =>
    {
        var print = new Print
        {
            Title = "Seeded print",
            PrinterId = printerId,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            StartDate = DateTimeOffset.UtcNow.AddHours(-1),
            CreatedById = creator.Id,
            UpdatedById = creator.Id,
        };
        db.Prints.Add(print);
        await db.SaveChangesAsync(Ct);
        db.PrintFilament.Add(new PrintFilament
        {
            PrintId = print.Id,
            FilamentId = spoolId,
            AmountMg = amountMg,
            Source = PrintFilament.SourceMeasurement.Weight,
            EstimatedSource = PrintFilament.SourceMeasurement.Weight,
        });
        await db.SaveChangesAsync(Ct);
        return print.Id;
    });
}
