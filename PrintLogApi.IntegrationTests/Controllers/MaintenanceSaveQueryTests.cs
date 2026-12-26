using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.PrinterMaintenance;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// Saving a maintenance entry reads the entry and its printer once each. It used to read both
/// again to update, a fourth time to clear the cache and a fifth to build the response, and
/// loaded the filament on the printer along the way.
/// </summary>
public class MaintenanceSaveQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(PrinterMaintenance Entry, Printer Second)> SeedAsync(Owner owner)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var category = await db.PrinterCategories.Select(c => c.Nickname).FirstAsync(Ct);
        var second = new Printer { Name = "Second printer", UserId = owner.User.Id, IsActive = true, CategoryNickname = category };
        var entry = new PrinterMaintenance
        {
            PrinterId = owner.Printer.Id,
            Date = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
            Category = "Nozzle",
            CreatedById = owner.User.Id,
            UpdatedById = owner.User.Id,
        };
        db.Printers.Add(second);
        db.PrinterMaintenance.Add(entry);
        await db.SaveChangesAsync(Ct);
        return (entry, second);
    }

    private Task<HttpResponseMessage> PutAsync(Owner owner, Guid id, long printerId)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/PrinterMaintenance/{id}")
        {
            Content = JsonContent.Create(new PutPrinterMaintenanceDto
            {
                Id = id,
                PrinterId = printerId,
                Done = true,
                Date = new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.Zero),
                Category = "Belts",
                Description = "Tightened",
                Notes = "Both",
                PriceValue = "12.50",
            }),
        };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, owner.User.OAuthUserId);
        return _client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Put_ReadsTheEntryAndThePrinterOnce()
    {
        var owner = await OwnerAsync(factory);
        var (entry, second) = await SeedAsync(owner);

        factory.Commands.Clear();
        var response = await PutAsync(owner, entry.Id, second.Id);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(factory.Commands.Recorded, c => c.Contains("FROM \"PrinterMaintenance\"", StringComparison.Ordinal));
        Assert.Single(factory.Commands.Recorded, c => c.Contains("FROM \"Printers\"", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Commands.Recorded, c => c.Contains("\"PrinterFilament\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Put_MovingAnEntry_SavesItAndAnswersWithTheNewPrinterAndItsCategory()
    {
        var owner = await OwnerAsync(factory);
        var (entry, second) = await SeedAsync(owner);

        var response = await PutAsync(owner, entry.Id, second.Id);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

        Assert.Equal(second.Id, body.GetProperty("printerId").GetInt64());
        var printer = body.GetProperty("printer");
        Assert.Equal("Second printer", printer.GetProperty("name").GetString());
        Assert.Equal(second.CategoryNickname, printer.GetProperty("category").GetProperty("nickname").GetString());
        Assert.True(body.GetProperty("done").GetBoolean());
        Assert.Equal("Belts", body.GetProperty("category").GetString());

        using var scope = factory.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<PrintLogContext>()
            .PrinterMaintenance.AsNoTracking().SingleAsync(m => m.Id == entry.Id, Ct);
        Assert.Equal(second.Id, saved.PrinterId);
        Assert.Equal(("Belts", "Tightened", "Both", "12.50", true), (saved.Category, saved.Description, saved.Notes, saved.PriceValue, saved.Done));
        Assert.Equal(owner.User.Id, saved.CreatedById);
    }

    [Fact]
    public async Task Put_OntoAnotherUsersPrinter_IsForbiddenAndSavesNothing()
    {
        var owner = await OwnerAsync(factory);
        var stranger = await OwnerAsync(factory);
        var (entry, _) = await SeedAsync(owner);

        var response = await PutAsync(owner, entry.Id, stranger.Printer.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<PrintLogContext>()
            .PrinterMaintenance.AsNoTracking().SingleAsync(m => m.Id == entry.Id, Ct);
        Assert.Equal((owner.Printer.Id, "Nozzle"), (saved.PrinterId, saved.Category));
    }
}
