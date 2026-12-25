using System.Net;
using System.Text;
using PrintLogApi.Controllers;
using PrintLogApi.IntegrationTests.Controllers;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;

namespace PrintLogApi.IntegrationTests.Spoolman;

/// <summary>
/// What one <c>/use</c> report costs once a print is running. Moonraker sends one every few
/// seconds for the length of every print, so this is the busiest path the Spoolman API has.
/// </summary>
public class SpoolmanUseQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARepeatedReport_ReadsTheOpenPrintAndTheBridgeInOneStatement_AndNoSpool()
    {
        var owner = await PublicReadSeed.OwnerAsync(factory);
        var secret = (await new SpoolmanTestSupport(factory.Services).ConnectAsync(owner.User, owner.Printer.Id)).Secret!;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            db.Prints.Add(new Print
            {
                Title = "Running",
                PrinterId = owner.Printer.Id,
                Status = Print.PrintStatus.Printing,
                ExternalSource = MoonrakerController.NotifierSource,
                CreatedById = owner.User.Id,
                UpdatedById = owner.User.Id,
            });
            await db.SaveChangesAsync(Ct);
        }

        // The first report builds the cached inventory and inserts the row.
        await UseAsync(secret, owner.Filament.SpoolNumber!.Value);

        factory.Commands.Clear();
        await UseAsync(secret, owner.Filament.SpoolNumber!.Value);

        var lookup = Assert.Single(factory.Commands.Recorded);
        Assert.Contains("\"Prints\"", lookup);
        Assert.Contains("\"Connections\"", lookup);
    }

    private async Task UseAsync(string secret, int spool)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/spoolman/api/v1/spool/{spool}/use")
        {
            Content = new StringContent("""{"use_length": 10}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = SpoolmanTestSupport.Basic(secret);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request, Ct)).StatusCode);
    }
}
