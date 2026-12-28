using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Services;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 9: spools belong to a workspace. Lists and creates use the active workspace, spool numbers
/// come from the workspace's counter, and a spool links to a print or a printer only inside its
/// own workspace (spec sections 4 and 5). Phase 0 keeps today's status codes.
/// </summary>
public class FilamentWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostFilament_SetsActiveWorkspaceId()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);

        var inShared = await PostFilamentAsync(owner, shared);
        var inPersonal = await PostFilamentAsync(owner, workspaceId: null);

        Assert.Equal(shared, await WorkspaceOfAsync(inShared.Id));
        Assert.Equal(owner.PersonalWorkspaceId, await WorkspaceOfAsync(inPersonal.Id));
    }

    [Fact]
    public async Task PostFilament_AsViewerInSharedWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));

        var response = await _kit.SendAsync(viewer, HttpMethod.Post, "/api/Filaments", NewFilament(), shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task FilamentSummary_ListsOnlyActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);
        var sharedSpool = await SeedSpoolAsync(owner, shared);

        Assert.Equal([personalSpool], await SummaryIdsAsync(owner, workspaceId: null));
        Assert.Equal([sharedSpool], await SummaryIdsAsync(owner, shared));
        Assert.Equal([sharedSpool], await SummaryIdsAsync(member, shared));
    }

    [Fact]
    public async Task GetFilament_AsViewerInSharedWorkspace_IsAllowed()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var spool = await SeedSpoolAsync(owner, shared);

        var response = await _kit.SendAsync(viewer, HttpMethod.Get, $"/api/Filaments/{spool}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PutFilament_AsMemberInSharedWorkspace_IsRefusedWithTodaysStatus()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var spool = await SeedSpoolAsync(owner, shared);

        var detail = await GetDetailAsync(owner, spool, shared);
        detail.DisplayName = "Renamed by a member";
        var response = await _kit.SendAsync(member, HttpMethod.Put, $"/api/Filaments/{spool}", detail, shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotEqual("Renamed by a member", await _kit.WithDbAsync(db => db.Filaments.Where(f => f.Id == spool).Select(f => f.DisplayName).SingleAsync(Ct)));
    }

    [Fact]
    public async Task PutFilament_AsAdminInSharedWorkspace_Saves()
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin));
        var spool = await SeedSpoolAsync(owner, shared);

        var detail = await GetDetailAsync(owner, spool, shared);
        detail.DisplayName = "Renamed by an admin";
        var response = await _kit.SendAsync(admin, HttpMethod.Put, $"/api/Filaments/{spool}", detail, shared);

        Assert.True(response.IsSuccessStatusCode, $"PUT returned {(int)response.StatusCode}");
        Assert.Equal("Renamed by an admin", await _kit.WithDbAsync(db => db.Filaments.Where(f => f.Id == spool).Select(f => f.DisplayName).SingleAsync(Ct)));
    }

    [Fact]
    public async Task NewSpool_NumberedFromWorkspaceCounter()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        await SetWorkspaceCounterAsync(shared, 41);

        var created = await PostFilamentAsync(owner, shared);

        Assert.Equal(42, created.SpoolNumber);
        Assert.Equal(42, await _kit.WithDbAsync(db => db.Workspaces.Where(w => w.Id == shared).Select(w => w.LastSpoolNumber).SingleAsync(Ct)));
    }

    [Fact]
    public async Task NewSpool_MayReuseANumberItsCreatorHoldsInAnotherWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);

        var personal = await PostFilamentAsync(owner, workspaceId: null);
        var inShared = await PostFilamentAsync(owner, shared);

        Assert.Equal(1, personal.SpoolNumber);
        Assert.Equal(1, inShared.SpoolNumber);
    }

    [Fact]
    public async Task ReserveSpoolNumber_AlsoAdvancesTheUsersCounter()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        await SetWorkspaceCounterAsync(shared, 41);

        await PostFilamentAsync(owner, shared);
        Assert.Equal(42, await UserCounterAsync(owner));

        // MAX, not assignment: a lower workspace counter never winds the user's counter back.
        await _kit.WithDbAsync(db => db.Users.Where(u => u.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSpoolNumber, 100), Ct));
        await PostFilamentAsync(owner, shared);
        Assert.Equal(100, await UserCounterAsync(owner));
    }

    [Fact]
    public async Task NewSpool_InPersonalWorkspace_CatchesUpWithAUserCounterThatMovedAhead()
    {
        // The previous release (and a rollback to it) numbers spools from Users.LastSpoolNumber
        // and leaves the personal workspace's counter behind; reserving from the stale counter
        // would collide with those spools on the (WorkspaceId, SpoolNumber) index.
        var owner = await _kit.NewUserAsync();
        await SetWorkspaceCounterAsync(owner.PersonalWorkspaceId, 10);
        await SeedNumberedSpoolAsync(owner, owner.PersonalWorkspaceId, 11);
        await _kit.WithDbAsync(db => db.Users.Where(u => u.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSpoolNumber, 11), Ct));

        var created = await PostFilamentAsync(owner, workspaceId: null);

        Assert.Equal(12, created.SpoolNumber);
    }

    [Fact]
    public async Task NewSpool_InSharedWorkspace_IgnoresItsCreatorsUserCounter()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        await _kit.WithDbAsync(db => db.Users.Where(u => u.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSpoolNumber, 50), Ct));

        var created = await PostFilamentAsync(owner, shared);

        Assert.Equal(1, created.SpoolNumber);
    }

    [Fact]
    public async Task NewSpool_InPersonalWorkspace_NeverSharesANumberWithThePreviousReleasesReservation()
    {
        // During a deploy the previous release reserves with one atomic increment of
        // Users.LastSpoolNumber, and its spool has no WorkspaceId yet, so the unique
        // (WorkspaceId, SpoolNumber) index cannot catch a duplicate. The interceptor runs that
        // increment between the two statements of this release's reservation.
        var owner = await _kit.NewUserAsync();
        await SetWorkspaceCounterAsync(owner.PersonalWorkspaceId, 5);
        await _kit.WithDbAsync(db => db.Users.Where(u => u.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSpoolNumber, 5), Ct));

        var previousRelease = new PreviousReleaseReservation(owner.Id);
        using var scope = factory.Services.CreateScope();
        var connection = scope.ServiceProvider.GetRequiredService<PrintLogContext>().Database.GetDbConnection();
        await using var db = new PrintLogContext(new DbContextOptionsBuilder<PrintLogContext>()
            .UseSqlite(connection)
            .AddInterceptors(previousRelease)
            .Options);
        var service = ActivatorUtilities.CreateInstance<FilamentService>(scope.ServiceProvider, db);

        var created = await service.AddFilament(NewFilament(), TestCallers.For(scope.ServiceProvider, owner.Id));

        Assert.NotNull(previousRelease.Reserved);
        Assert.NotEqual(previousRelease.Reserved, created.SpoolNumber);
    }

    /// <summary>
    /// Runs the previous release's reservation (an atomic increment of the user's counter) just
    /// before the second counter UPDATE this release issues for one spool.
    /// </summary>
    private sealed class PreviousReleaseReservation(long userId) : DbCommandInterceptor
    {
        private int _counterUpdates;

        public int? Reserved { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interleave(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interleave(command);
            return ValueTask.FromResult(result);
        }

        private void Interleave(DbCommand command)
        {
            if (!command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                !command.CommandText.Contains("LastSpoolNumber", StringComparison.Ordinal) ||
                ++_counterUpdates != 2)
            {
                return;
            }

            using var previous = command.Connection!.CreateCommand();
            previous.Transaction = command.Transaction;
            previous.CommandText = $"""UPDATE "Users" SET "LastSpoolNumber" = "LastSpoolNumber" + 1 WHERE "Id" = {userId} RETURNING "LastSpoolNumber" """;
            Reserved = Convert.ToInt32(previous.ExecuteScalar());
        }
    }

    [Fact]
    public async Task GetFilamentBySpoolNumber_LooksInTheActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personal = await PostFilamentAsync(owner, workspaceId: null);
        var inShared = await PostFilamentAsync(owner, shared);

        var response = await _kit.SendAsync(owner, HttpMethod.Get, "/api/Filaments/by-number/1", workspaceId: shared);
        response.EnsureSuccessStatusCode();

        var found = (await response.Content.ReadFromJsonAsync<FilamentDetailDto>(Ct))!;
        Assert.Equal(inShared.Id, found.Id);
        Assert.NotEqual(personal.Id, found.Id);
    }

    [Fact]
    public async Task AddPrint_WithSpoolFromAnotherWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);

        var body = new AddPrintDTO
        {
            Title = "Cross-workspace spool",
            PrinterId = sharedPrinter,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            FilamentUsage = [new PrintFilamentSummaryDto { Filament = new FilamentSummaryDto { Id = personalSpool }, AmountMg = 1_000 }],
        };
        var response = await _kit.SendAsync(owner, HttpMethod.Post, "/api/Prints", body, shared);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await _kit.WithDbAsync(db => db.PrintFilament.AnyAsync(pf => pf.FilamentId == personalSpool, Ct)));
    }

    [Fact]
    public async Task LoadSlot_WithSpoolFromAnotherWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);

        var response = await _kit.SendAsync(owner, HttpMethod.Put, $"/api/Printers/{sharedPrinter}/slots/0",
            new LoadPrinterSlotDto { FilamentId = personalSpool }, shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(await _kit.WithDbAsync(db => db.PrinterFilament.AnyAsync(pf => pf.FilamentId == personalSpool, Ct)));
    }

    [Fact]
    public async Task UsageRow_WithSpoolFromAnotherWorkspace_DoesNotCountTowardRemaining()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId);
        await _kit.WithDbAsync(async db =>
        {
            var print = new Print
            {
                Title = "Written around the check",
                PrinterId = sharedPrinter,
                CreatedById = owner.Id,
                UpdatedById = owner.Id,
                StartDate = DateTimeOffset.UtcNow,
                Status = Print.PrintStatus.Success,
                ViewStatus = Print.PrintViewStatus.Private,
            };
            db.Prints.Add(print);
            await db.SaveChangesAsync(Ct);
            db.PrintFilament.Add(new PrintFilament { PrintId = print.Id, FilamentId = personalSpool, AmountMg = 100_000, Source = PrintFilament.SourceMeasurement.Weight });
            return await db.SaveChangesAsync(Ct);
        });

        var detail = await GetDetailAsync(owner, personalSpool, workspaceId: null);

        Assert.Equal(1_000_000, detail.FilamentRemaining);
    }

    // ---- helpers ----

    private static AddFilamentDto NewFilament() => new()
    {
        DisplayName = $"Workspace spool {Guid.NewGuid():N}",
        Brand = "Polymaker",
        MaterialType = "PLA",
        ColorHex = "000000",
        MaterialDensityGramPerCubicCm = 1.24,
        IsActive = true,
    };

    private async Task<FilamentDetailDto> PostFilamentAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Post, "/api/Filaments", NewFilament(), workspaceId);
        Assert.True(response.IsSuccessStatusCode, $"POST /api/Filaments returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<FilamentDetailDto>(Ct))!;
    }

    private async Task<FilamentDetailDto> GetDetailAsync(TestUser user, Guid id, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, $"/api/Filaments/{id}", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<FilamentDetailDto>(Ct))!;
    }

    private Task<long?> WorkspaceOfAsync(Guid filamentId) =>
        _kit.WithDbAsync(db => db.Filaments.Where(f => f.Id == filamentId).Select(f => f.WorkspaceId).SingleAsync(Ct));

    private Task<int> UserCounterAsync(TestUser user) =>
        _kit.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.LastSpoolNumber).SingleAsync(Ct));

    private Task<int> SetWorkspaceCounterAsync(long workspaceId, int value) =>
        _kit.WithDbAsync(db => db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastSpoolNumber, value), Ct));

    private async Task<List<Guid>> SummaryIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Filaments?pageSize=100&includeInactive=true", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<FilamentSummaryDto>>(Ct);
        return page!.Items.Select(f => f.Id).ToList();
    }

    private Task<long> SeedPrinterAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var printer = new Printer { Name = $"Seeded {Guid.NewGuid():N}", Make = "Bambu Lab", Model = "P1S", UserId = owner.Id, WorkspaceId = workspaceId, IsActive = true };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    });

    private Task<Guid> SeedNumberedSpoolAsync(TestUser owner, long workspaceId, int spoolNumber) => _kit.WithDbAsync(async db =>
    {
        var id = await SeedSpoolAsync(owner, workspaceId);
        await db.Filaments.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.SpoolNumber, spoolNumber), Ct);
        return id;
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
