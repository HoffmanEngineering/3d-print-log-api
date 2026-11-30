using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using PrintLogApi.Email;
using PrintLogApi.IntegrationTests.Analytics;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

/// <summary>
/// The snapshot run. Every test uses its own year, so the users other tests seed into the shared
/// database never join its community.
/// </summary>
public class YearRecapSnapshotServiceTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public YearRecapSnapshotServiceTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int year, int month, int day, int hour = 12) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    private static YearRecapSnapshotService Service(IServiceScope scope, IYearRecapCalculator? calculator = null, int batchSize = 2, TimeSpan? maxRun = null, TimeProvider? clock = null)
    {
        var sp = scope.ServiceProvider;
        return new YearRecapSnapshotService(
            sp.GetRequiredService<PrintLogContext>(),
            calculator ?? sp.GetRequiredService<IYearRecapCalculator>(),
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new YearRecapOptions
            {
                BatchSize = batchSize,
                BatchDelay = TimeSpan.Zero,
                PerUserDelay = TimeSpan.Zero,
                MaxRunDuration = maxRun ?? TimeSpan.FromHours(1),
            }),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { DefaultTimeZone = "UTC" }),
            clock ?? TimeProvider.System,
            NullLogger<YearRecapSnapshotService>.Instance);
    }

    private async Task<User> UserWithPrintsAsync(string? zone, params DateTimeOffset[] prints)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await EmailTestData.CreateUserAsync(db);
        if (zone is not null)
        {
            await CampaignTestData.SetZoneAsync(db, user.Id, zone);
        }
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        foreach (var at in prints)
        {
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, at);
        }
        return user;
    }

    private async Task<int> RunAsync(int year, DateTimeOffset now, IYearRecapCalculator? calculator = null)
    {
        using var scope = _factory.Services.CreateScope();
        return (await Service(scope, calculator).RunAsync(year, now, Ct)).Computed;
    }

    private async Task PublishAsync(long userId, int year, string slug)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecaps.Where(r => r.UserId == userId && r.Year == year)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PublicSlug, slug).SetProperty(r => r.IsPublic, true), Ct);
    }

    private async Task DeletePrintsAsync(long userId)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints.Where(p => p.CreatedById == userId).ExecuteDeleteAsync(Ct);
    }

    private async Task AddPrintAsync(long userId, DateTimeOffset at)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var printer = await db.Printers.FirstAsync(p => p.UserId == userId, Ct);
        await CampaignTestData.PrintAsync(db, userId, printer.Id, at);
    }

    private async Task<List<YearRecap>> RowsAsync(int year)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecaps.AsNoTracking()
            .Where(r => r.Year == year).OrderBy(r => r.UserId).ToListAsync(Ct);
    }

    private async Task<YearRecapCommunity?> CommunityAsync(int year)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecapCommunities.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Year == year, Ct);
    }

    [Fact]
    public async Task Run_WritesOneRowPerEligibleUser_AndCommunityRow()
    {
        const int year = 2031;
        var a = await UserWithPrintsAsync(null, At(year, 3, 1), At(year, 4, 1));
        var b = await UserWithPrintsAsync(null, At(year, 5, 1));
        var c = await UserWithPrintsAsync(null, At(year, 6, 1));
        await UserWithPrintsAsync(null, At(year - 1, 6, 1)); // previous year only

        var written = await RunAsync(year, At(year, 12, 10));

        Assert.Equal(3, written);
        var rows = await RowsAsync(year);
        Assert.Equal([a.Id, b.Id, c.Id], rows.Select(r => r.UserId));
        Assert.All(rows, r => Assert.Equal(1, r.Version));
        Assert.All(rows, r => Assert.Equal(PersonaRules.Maker, r.PersonaKey));
        Assert.Equal(2, YearRecapJson.ReadStats(rows[0].StatsJson)!.PrintCount);

        var community = await CommunityAsync(year);
        Assert.NotNull(community);
        Assert.Equal(3, community.EligibleUsers);
        Assert.False(community.IsFinal);
        var stats = YearRecapJson.ReadCommunity(community.StatsJson)!;
        Assert.Equal(4, stats.Prints);
        Assert.Equal(3, stats.Printers);
        Assert.Equal(3, stats.Personas[PersonaRules.Maker]);
    }

    [Fact]
    public async Task Run_Twice_SameDay_NoDuplicates_VersionUnchangedWhenStatsEqual()
    {
        const int year = 2032;
        var a = await UserWithPrintsAsync(null, At(year, 3, 1));
        var b = await UserWithPrintsAsync(null, At(year, 5, 1));
        var now = At(year, 12, 10);

        await RunAsync(year, now);
        var first = await RowsAsync(year);

        // A new print for b only.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var printer = await db.Printers.FirstAsync(p => p.UserId == b.Id, Ct);
            await CampaignTestData.PrintAsync(db, b.Id, printer.Id, At(year, 6, 1));
        }
        await RunAsync(year, now.AddHours(1));
        var second = await RowsAsync(year);

        Assert.Equal(2, second.Count);
        Assert.Equal(first.Single(r => r.UserId == a.Id).Version, second.Single(r => r.UserId == a.Id).Version);
        Assert.Equal(first.Single(r => r.UserId == b.Id).Version + 1, second.Single(r => r.UserId == b.Id).Version);
        Assert.Equal(now.AddHours(1), second.Single(r => r.UserId == a.Id).ComputedAt);
    }

    [Fact]
    public async Task FinalRows_AreNotRewritten()
    {
        const int year = 2033;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));
        var afterYear = At(year + 1, 1, 5);

        await RunAsync(year, afterYear);
        var final = (await RowsAsync(year)).Single(r => r.UserId == user.Id);
        Assert.True(final.IsFinal);

        // A late-logged print for the year: the final snapshot stays as it was.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var printer = await db.Printers.FirstAsync(p => p.UserId == user.Id, Ct);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, At(year, 7, 1));
        }
        await RunAsync(year, afterYear.AddDays(1));

        var after = (await RowsAsync(year)).Single(r => r.UserId == user.Id);
        Assert.Equal(final.StatsJson, after.StatsJson);
        Assert.Equal(final.ComputedAt, after.ComputedAt);
        Assert.Equal(final.Version, after.Version);
    }

    // Review Focus 1: a user's snapshot is final only three days after their own local year has
    // ended (late bridge uploads, prints still running at midnight).
    [Fact]
    public async Task IsFinal_ByZone_AfterTheGrace()
    {
        const int year = 2034;
        var ahead = await UserWithPrintsAsync("Pacific/Kiritimati", At(year, 6, 1));
        var behind = await UserWithPrintsAsync("Etc/GMT+12", At(year, 6, 1));

        // The year ends Dec 31 10:00Z in Kiritimati (UTC+14) and Jan 1 12:00Z at UTC-12.
        await RunAsync(year, new DateTimeOffset(year + 1, 1, 3, 9, 59, 0, TimeSpan.Zero));
        Assert.All(await RowsAsync(year), r => Assert.False(r.IsFinal));

        await RunAsync(year, new DateTimeOffset(year + 1, 1, 4, 10, 30, 0, TimeSpan.Zero));
        var rows = await RowsAsync(year);
        Assert.True(rows.Single(r => r.UserId == ahead.Id).IsFinal);
        Assert.False(rows.Single(r => r.UserId == behind.Id).IsFinal);
        Assert.False((await CommunityAsync(year))!.IsFinal);

        await RunAsync(year, new DateTimeOffset(year + 1, 1, 4, 12, 0, 0, TimeSpan.Zero));
        rows = await RowsAsync(year);
        Assert.True(rows.Single(r => r.UserId == behind.Id).IsFinal);
        Assert.True((await CommunityAsync(year))!.IsFinal);
    }

    [Fact]
    public async Task DeletedUser_IsSkipped()
    {
        const int year = 2035;
        var kept = await UserWithPrintsAsync(null, At(year, 3, 1));
        var leaving = await UserWithPrintsAsync(null, At(year, 3, 1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.Users.Where(u => u.Id == leaving.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.DeactivationDateTime, DateTimeOffset.UtcNow), Ct);
        }

        await RunAsync(year, At(year, 12, 10));

        Assert.Equal([kept.Id], (await RowsAsync(year)).Select(r => r.UserId));
        Assert.Equal(1, (await CommunityAsync(year))!.EligibleUsers);
    }

    [Fact]
    public async Task OneUserThrows_RunContinues()
    {
        const int year = 2036;
        var a = await UserWithPrintsAsync(null, At(year, 3, 1));
        var broken = await UserWithPrintsAsync(null, At(year, 3, 1));
        var c = await UserWithPrintsAsync(null, At(year, 3, 1));

        using var scope = _factory.Services.CreateScope();
        var real = scope.ServiceProvider.GetRequiredService<IYearRecapCalculator>();
        var result = await Service(scope, new ThrowingCalculator(real, broken.Id)).RunAsync(year, At(year, 12, 10), Ct);

        Assert.Equal(new YearRecapRunResult(2, 1, true), result);
        Assert.Equal([a.Id, c.Id], (await RowsAsync(year)).Select(r => r.UserId));
        Assert.Equal(2, (await CommunityAsync(year))!.EligibleUsers);
    }

    [Fact]
    public async Task UserWithNoPrintsLeft_RowRemoved()
    {
        const int year = 2037;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));
        await RunAsync(year, At(year, 12, 1));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.Prints.Where(p => p.CreatedById == user.Id).ExecuteDeleteAsync(Ct);
        }

        await RunAsync(year, At(year, 12, 2));

        Assert.Empty(await RowsAsync(year));
    }

    [Fact]
    public async Task ComputeOne_WritesRow_ThenStoredRowForADay()
    {
        const int year = 2038;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));
        var now = At(year, 12, 10);

        using (var scope = _factory.Services.CreateScope())
        {
            var row = await Service(scope).ComputeOneAsync(user.Id, year, now, Ct);
            Assert.NotNull(row);
            Assert.Equal(1, YearRecapJson.ReadStats(row.StatsJson)!.PrintCount);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var printer = await db.Printers.FirstAsync(p => p.UserId == user.Id, Ct);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, At(year, 4, 1));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var service = Service(scope);
            Assert.Equal(1, YearRecapJson.ReadStats((await service.ComputeOneAsync(user.Id, year, now.AddHours(23), Ct))!.StatsJson)!.PrintCount);
            Assert.Equal(2, YearRecapJson.ReadStats((await service.ComputeOneAsync(user.Id, year, now.AddHours(24), Ct))!.StatsJson)!.PrintCount);
        }
    }

    [Fact]
    public void Percentile_SuppressedUnder200Users()
    {
        var b = new Breakpoints(1, 2, 3, 4, 5);
        Assert.Null(YearRecapCommunityStats.Percentile(100, b, 199));
        Assert.Equal(1, YearRecapCommunityStats.Percentile(100, b, 200));
    }

    [Theory]
    [InlineData(500, 1)]
    [InlineData(400, 5)]
    [InlineData(300, 10)]
    [InlineData(200, 25)]
    [InlineData(199, null)]
    [InlineData(0, null)]
    public void Percentile_Buckets(double value, int? expected)
        => Assert.Equal(expected, YearRecapCommunityStats.Percentile(value, new Breakpoints(100, 200, 300, 400, 500), 1000));

    [Fact]
    public void Breakpoints_NearestRank()
    {
        var b = Breakpoints.Of(Enumerable.Range(1, 100).Select(i => (double)i));
        Assert.Equal(new Breakpoints(50, 75, 90, 95, 99), b);
        Assert.Equal(new Breakpoints(0, 0, 0, 0, 0), Breakpoints.Of([]));
    }

    // ---------- keeping rows (review item 1) ----------

    [Fact]
    public async Task FailedUser_KeepsTheirRow()
    {
        const int year = 2051;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));
        await RunAsync(year, At(year, 12, 1));
        await PublishAsync(user.Id, year, "keepme0001");

        using (var scope = _factory.Services.CreateScope())
        {
            var real = scope.ServiceProvider.GetRequiredService<IYearRecapCalculator>();
            Assert.Equal(1, (await Service(scope, new ThrowingCalculator(real, user.Id)).RunAsync(year, At(year, 12, 2), Ct)).Failed);
        }

        var row = Assert.Single(await RowsAsync(year));
        Assert.Equal("keepme0001", row.PublicSlug);
        Assert.True(row.IsPublic);
    }

    [Fact]
    public async Task TooManyFailures_RemovesNothing()
    {
        const int year = 2052;
        var gone = await UserWithPrintsAsync(null, At(year, 3, 1));
        var broken = await UserWithPrintsAsync(null, At(year, 3, 1));
        await RunAsync(year, At(year, 12, 1));
        await DeletePrintsAsync(gone.Id);

        // One failure among the users computed is over 5%: nothing is deleted, not even the user
        // with no prints left.
        using (var scope = _factory.Services.CreateScope())
        {
            var real = scope.ServiceProvider.GetRequiredService<IYearRecapCalculator>();
            await Service(scope, new ThrowingCalculator(real, broken.Id)).RunAsync(year, At(year, 12, 2), Ct);
        }
        Assert.Equal(2, (await RowsAsync(year)).Count);

        await RunAsync(year, At(year, 12, 3));
        Assert.Equal([broken.Id], (await RowsAsync(year)).Select(r => r.UserId));
    }

    [Fact]
    public async Task PublishedRow_IsWithdrawnNotDeleted_AndComesBack()
    {
        const int year = 2053;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));
        var other = await UserWithPrintsAsync(null, At(year, 4, 1));
        await RunAsync(year, At(year, 12, 1));
        await PublishAsync(user.Id, year, "tombstone1");
        await DeletePrintsAsync(user.Id);

        await RunAsync(year, At(year, 12, 2));

        var row = (await RowsAsync(year)).Single(r => r.UserId == user.Id);
        Assert.True(row.IsWithdrawn);
        Assert.False(row.IsPublic);
        Assert.Equal("tombstone1", row.PublicSlug);
        Assert.Equal(1, (await CommunityAsync(year))!.EligibleUsers);
        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Null(await Service(scope).ComputeOneAsync(user.Id, year, At(year, 12, 2, 13), Ct));
        }

        await AddPrintAsync(user.Id, At(year, 5, 1));
        await RunAsync(year, At(year, 12, 3));

        row = (await RowsAsync(year)).Single(r => r.UserId == user.Id);
        Assert.False(row.IsWithdrawn);
        Assert.Equal("tombstone1", row.PublicSlug);
        Assert.Equal(2, (await CommunityAsync(year))!.EligibleUsers);
        Assert.Contains(other.Id, (await RowsAsync(year)).Select(r => r.UserId));
    }

    // A first visit inserts the row while the job is computing the same user: the job updates it
    // rather than failing on the primary key (and then deleting it as a failure would have).
    [Fact]
    public async Task FirstVisitDuringTheRun_JobUpdatesTheRow()
    {
        const int year = 2054;
        var user = await UserWithPrintsAsync(null, At(year, 3, 1));

        using var scope = _factory.Services.CreateScope();
        var real = scope.ServiceProvider.GetRequiredService<IYearRecapCalculator>();
        var racing = new RacingCalculator(real, _factory.Services, user.Id, At(year, 12, 1, 11));
        var result = await Service(scope, racing).RunAsync(year, At(year, 12, 1), Ct);

        Assert.Equal(new YearRecapRunResult(1, 0, true), result);
        var row = Assert.Single(await RowsAsync(year));
        Assert.Equal(At(year, 12, 1), row.ComputedAt);
    }

    // ---------- run duration (review item 4) ----------

    [Fact]
    public async Task Run_StopsAtMaxDuration_AndTheNextRunStartsWithTheUsersItMissed()
    {
        const int year = 2055;
        var a = await UserWithPrintsAsync(null, At(year, 3, 1));
        var b = await UserWithPrintsAsync(null, At(year, 3, 1));
        var c = await UserWithPrintsAsync(null, At(year, 3, 1));
        var clock = new SettableTimeProvider(At(year, 12, 1));

        using (var scope = _factory.Services.CreateScope())
        {
            var real = scope.ServiceProvider.GetRequiredService<IYearRecapCalculator>();
            var slow = new SlowCalculator(real, clock, TimeSpan.FromMinutes(40));
            var first = await Service(scope, slow, batchSize: 10, maxRun: TimeSpan.FromHours(1), clock: clock).RunAsync(year, At(year, 12, 1), Ct);
            Assert.Equal(new YearRecapRunResult(2, 0, false), first);
            Assert.Equal([a.Id, b.Id], (await RowsAsync(year)).Select(r => r.UserId));
            Assert.False((await CommunityAsync(year))!.IsFinal);

            var second = await Service(scope, slow, batchSize: 10, maxRun: TimeSpan.FromHours(1), clock: clock).RunAsync(year, At(year, 12, 2), Ct);
            Assert.Equal(2, second.Computed);
            Assert.Equal([c.Id, a.Id], slow.Seen.Skip(2));
        }

        Assert.Equal(3, (await RowsAsync(year)).Count);
    }

    /// <summary>Inserts the user's row from another scope (a first visit) while "computing" them.</summary>
    private sealed class RacingCalculator(IYearRecapCalculator inner, IServiceProvider services, long racer, DateTimeOffset visitAt) : IYearRecapCalculator
    {
        public async Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
        {
            var stats = await inner.ComputeAsync(userId, year, zone, now, ct);
            if (userId == racer)
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
                db.YearRecaps.Add(new YearRecap { UserId = userId, Year = year, StatsJson = YearRecapJson.Write(stats!), PersonaKey = PersonaRules.Maker, ComputedAt = visitAt, Version = 1 });
                await db.SaveChangesAsync(ct);
            }

            return stats;
        }
    }

    /// <summary>Each user takes <c>cost</c> of the clock.</summary>
    private sealed class SlowCalculator(IYearRecapCalculator inner, SettableTimeProvider clock, TimeSpan cost) : IYearRecapCalculator
    {
        public List<long> Seen { get; } = [];

        public Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
        {
            Seen.Add(userId);
            clock.SetUtcNow(clock.GetUtcNow() + cost);
            return inner.ComputeAsync(userId, year, zone, now, ct);
        }
    }

    private sealed class ThrowingCalculator(IYearRecapCalculator inner, long failFor) : IYearRecapCalculator
    {
        public Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
            => userId == failFor ? throw new InvalidOperationException("boom") : inner.ComputeAsync(userId, year, zone, now, ct);
    }
}
