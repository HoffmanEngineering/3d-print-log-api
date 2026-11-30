using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.Models;
using PrintLogApi.Services;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class YearRecapSchemaTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public YearRecapSchemaTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static YearRecap Recap(long userId, int year = 2026, string? slug = null) => new()
    {
        UserId = userId,
        Year = year,
        StatsJson = "{}",
        PersonaKey = "maker",
        PublicSlug = slug,
        ComputedAt = DateTimeOffset.UtcNow,
        Version = 1,
    };

    [Fact]
    public async Task DuplicatePublicSlug_IsRejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var a = await EmailTestData.CreateUserAsync(db);
        var b = await EmailTestData.CreateUserAsync(db);
        var slug = Guid.NewGuid().ToString("N")[..10];

        db.YearRecaps.Add(Recap(a.Id, slug: slug));
        await db.SaveChangesAsync(Ct);

        db.YearRecaps.Add(Recap(b.Id, slug: slug));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task NullSlugs_DoNotCollide()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var a = await EmailTestData.CreateUserAsync(db);
        var b = await EmailTestData.CreateUserAsync(db);

        db.YearRecaps.AddRange(Recap(a.Id), Recap(b.Id));
        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task DuplicateGoalMetric_IsRejected()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await EmailTestData.CreateUserAsync(db);

        db.PrintGoals.Add(new PrintGoal { UserId = user.Id, Year = 2027, Metric = PrintGoalMetric.Prints, Target = 100, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);

        db.PrintGoals.Add(new PrintGoal { UserId = user.Id, Year = 2027, Metric = PrintGoalMetric.Prints, Target = 200, CreatedAt = DateTimeOffset.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task DeletingUser_RemovesRecapsAndGoals()
    {
        long userId;
        using (var seed = _factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<PrintLogContext>();
            var user = await EmailTestData.CreateUserAsync(db);
            userId = user.Id;
            db.YearRecaps.Add(Recap(userId, slug: Guid.NewGuid().ToString("N")[..10]));
            db.PrintGoals.Add(new PrintGoal { UserId = userId, Year = 2027, Metric = PrintGoalMetric.Hours, Target = 50, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var deletion = scope.ServiceProvider.GetRequiredService<IUserDeletionService>();
        var tracked = await context.Users.SingleAsync(u => u.Id == userId, Ct);

        await deletion.DeleteAllDataForUser(tracked);

        Assert.Equal(0, await context.YearRecaps.CountAsync(r => r.UserId == userId, Ct));
        Assert.Equal(0, await context.PrintGoals.CountAsync(g => g.UserId == userId, Ct));
    }
}
