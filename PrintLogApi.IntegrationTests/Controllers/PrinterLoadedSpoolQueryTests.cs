using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// A printer's detail and its loaded spools work out what is left on each spool in SQL. They used
/// to load every adjustment and every print of every loaded spool, in one join that multiplies
/// the two, to add them up in memory. Connectors poll this.
/// </summary>
public class PrinterLoadedSpoolQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The seeded spool with three prints of 12 g and two adjustments netting -5 g.</summary>
    private async Task<Owner> SeedAsync()
    {
        var owner = await OwnerAsync(factory);
        for (var i = 0; i < 3; i++)
        {
            await PrintAsync(factory, owner);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        FilamentAdjustment Adjustment(int mg) => new()
        {
            FilamentId = owner.Filament.Id,
            Source = FilamentAdjustment.SourceMeasurement.Weight,
            AmountMg = mg,
            CreatedById = owner.User.Id,
            UpdatedById = owner.User.Id,
        };
        db.FilamentAdjustments.AddRange(Adjustment(-8_000), Adjustment(3_000));
        await db.SaveChangesAsync(Ct);
        return owner;
    }

    [Theory]
    [InlineData("")]
    [InlineData("/filament")]
    public async Task LoadedSpool_HasItsRemainingFigure_FromOneStatement(string path)
    {
        var owner = await SeedAsync();

        factory.Commands.Clear();
        var body = await GetJsonAsync(_client, $"/api/Printers/{owner.Printer.Id}{path}", Caller.Owner, owner);
        var commands = factory.Commands.Recorded;

        var loaded = path == "" ? body.GetProperty("loadedFilaments") : body;
        var spool = Assert.Single(loaded.EnumerateArray()).GetProperty("filament");
        Assert.Equal(owner.Filament.Id, spool.GetProperty("id").GetGuid());
        // 1 kg, less three prints of 12 g, less 5 g of adjustments.
        Assert.Equal(959_000, spool.GetProperty("filamentRemaining").GetInt64());

        Assert.Equal(LoadedPrinterName, spool.GetProperty("loadedInPrinter").GetProperty("name").GetString());

        // One statement reads the usage, and it adds the rows up rather than returning them.
        var usage = Assert.Single(commands, c => c.Contains("\"PrintFilament\"", StringComparison.Ordinal));
        Assert.Contains("SUM(", usage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PrinterWithNothingLoaded_ReturnsAnEmptyList()
    {
        var owner = await OwnerAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.PrinterFilament.Where(pf => pf.PrinterId == owner.Printer.Id).ExecuteDeleteAsync(Ct);
        }

        var body = await GetJsonAsync(_client, $"/api/Printers/{owner.Printer.Id}", Caller.Owner, owner);

        Assert.Empty(body.GetProperty("loadedFilaments").EnumerateArray());
    }
}
