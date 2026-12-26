using System.Net;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Profiles;
using PrintLogApi.Services;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// <c>GET /api/Filaments/{id}</c> adds up a spool's prints in SQL. It used to load every print
/// that ever used the spool, with its printer, to work out three numbers.
/// </summary>
public class FilamentDetailQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The seeded spool with a row of every kind the usage rule treats differently: two rows on
    /// one print, an estimate only, a length only, and another user's print, which must not count.
    /// Plus two adjustments and a tag.
    /// </summary>
    private async Task<Owner> SeedAsync(bool tracked)
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner);
        var second = await PrintAsync(factory, owner);
        var stranger = await OwnerAsync(factory);
        var foreign = await PrintAsync(factory, stranger);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        PrintFilament Row(Print on, int? mg = null, int? estimatedMg = null, double? length = null) => new()
        {
            PrintId = on.Id,
            FilamentId = owner.Filament.Id,
            AmountMg = mg,
            EstimatedAmountMg = estimatedMg,
            LengthInM = length,
            Source = length is null ? PrintFilament.SourceMeasurement.Weight : PrintFilament.SourceMeasurement.Length,
            EstimatedSource = PrintFilament.SourceMeasurement.Weight,
        };
        db.PrintFilament.AddRange(
            Row(print, mg: 1_500), Row(second, estimatedMg: 700), Row(second, length: 2.5), Row(foreign, mg: 99_000));
        FilamentAdjustment Adjustment(int mg) => new()
        {
            FilamentId = owner.Filament.Id,
            Source = FilamentAdjustment.SourceMeasurement.Weight,
            AmountMg = mg,
            CreatedById = owner.User.Id,
            UpdatedById = owner.User.Id,
        };
        db.FilamentAdjustments.AddRange(Adjustment(-8_000), Adjustment(3_000));
        db.FilamentTags.Add(new FilamentTag { FilamentId = owner.Filament.Id, UserId = owner.User.Id, Uid = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant() });
        await db.SaveChangesAsync(Ct);
        if (!tracked)
        {
            await db.Filaments.Where(f => f.Id == owner.Filament.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.InitialNominalWeightMg, (long?)null), Ct);
        }
        return owner;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Detail_GivesTheFiguresTheLoadedPrintsWouldGive(bool tracked)
    {
        var owner = await SeedAsync(tracked);

        var body = await GetJsonAsync(_client, $"/api/Filaments/{owner.Filament.Id}", Caller.Owner, owner);

        // The in-memory map over every print loaded: what this endpoint used to return.
        using var scope = factory.Services.CreateScope();
        var filament = await scope.ServiceProvider.GetRequiredService<IFilamentService>().GetFilamentById(owner.Filament.Id);
        var expected = scope.ServiceProvider.GetRequiredService<IMapper>().Map<FilamentDetailDto>(filament);
        Assert.Equal(2, expected.PrintCount);
        Assert.Equal(tracked, expected.FilamentRemaining.HasValue);

        Assert.Equal(expected.PrintCount, body.GetProperty("printCount").GetInt32());
        Assert.Equal(expected.TotalUsedMg, body.GetProperty("totalUsedMg").GetInt64());
        var remaining = body.GetProperty("filamentRemaining");
        Assert.Equal(expected.FilamentRemaining, remaining.ValueKind == System.Text.Json.JsonValueKind.Null ? null : remaining.GetInt64());
        Assert.Equal(2, body.GetProperty("filamentAdjustments").GetArrayLength());
        Assert.Equal(1, body.GetProperty("tagUids").GetArrayLength());
        Assert.Equal("filament", body.GetProperty("materialCategoryNickname").GetString());
    }

    [Fact]
    public async Task Detail_NeverReturnsThePrintsRows()
    {
        var owner = await SeedAsync(tracked: true);

        factory.Commands.Clear();
        await GetJsonAsync(_client, $"/api/Filaments/{owner.Filament.Id}", Caller.Owner, owner);

        Assert.All(
            factory.Commands.Recorded.Where(c => c.Contains("\"PrintFilament\"", StringComparison.Ordinal)),
            c => Assert.Contains("SUM(", c, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(factory.Commands.Recorded, c => c.Contains("\"Title\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherUsersSpool_IsForbidden_AndAnUnknownOneNotFound()
    {
        var owner = await OwnerAsync(factory);
        var other = await OtherUserAsync(factory);

        var forbidden = await GetAsync(_client, $"/api/Filaments/{owner.Filament.Id}", Caller.OtherUser, owner, other);
        var missing = await GetAsync(_client, $"/api/Filaments/{Guid.NewGuid()}", Caller.Owner, owner);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>
    /// Compiled through the SQL Server provider, which SQLite cannot stand in for: an aggregate
    /// that reads the outer spool's columns is error 8124 there (FilamentSqlServerTranslationTests).
    /// </summary>
    [Fact]
    public void Figures_TranslateForSqlServerWithoutAnOuterReferenceInTheSum()
    {
        using var context = new PrintLogContext(new DbContextOptionsBuilder<PrintLogContext>()
            .UseSqlServer("Server=unused;Database=unused;Trusted_Connection=True;")
            .Options);

        var sql = context.Filaments.Select(FilamentProfile.DetailFigures).ToQueryString();

        var start = sql.IndexOf("SUM(CASE", StringComparison.Ordinal);
        Assert.True(start >= 0, sql);
        Assert.DoesNotContain("[f].", sql[start..sql.IndexOf("END)", start, StringComparison.Ordinal)]);
        Assert.Contains("SELECT DISTINCT", sql);
    }
}
