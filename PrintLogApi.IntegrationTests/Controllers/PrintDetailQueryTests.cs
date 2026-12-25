using System.Net;
using PrintLogApi.IntegrationTests.Sync;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;
using static PrintLogApi.Models.Print;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// <c>GET /api/Prints/{id}</c> reads a print's detail once. It used to load the whole print
/// (images, comments, usage, spools) to check who may see it, then query it all again for the
/// response.
/// </summary>
public class PrintDetailQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static bool ReadsUsage(string sql) => sql.Contains("\"PrintFilament\"", StringComparison.Ordinal);

    [Theory]
    [InlineData(PrintViewStatus.Public, Caller.Anonymous)]
    [InlineData(PrintViewStatus.Private, Caller.Owner)]
    public async Task ReadablePrint_ReadsItsUsageRowsOnce(PrintViewStatus view, Caller caller)
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner, view);

        factory.Commands.Clear();
        var body = await GetJsonAsync(_client, $"/api/Prints/{print.Id}", caller, owner);

        Assert.Equal(2, body.GetProperty("filamentUsage").GetArrayLength());
        Assert.Single(factory.Commands.Recorded, ReadsUsage);
    }

    [Theory]
    [InlineData(Caller.Anonymous)]
    [InlineData(Caller.OtherUser)]
    public async Task PrivatePrint_IsRefusedWithoutReadingItsUsage(Caller caller)
    {
        var owner = await OwnerAsync(factory);
        var other = await OtherUserAsync(factory);
        var print = await PrintAsync(factory, owner, PrintViewStatus.Private);

        factory.Commands.Clear();
        var response = await GetAsync(_client, $"/api/Prints/{print.Id}", caller, owner, other);

        Assert.False(response.IsSuccessStatusCode);
        Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(factory.Commands.Recorded, ReadsUsage);
    }

    [Fact]
    public async Task UnknownPrint_IsNotFound()
    {
        var owner = await OwnerAsync(factory);

        var response = await GetAsync(_client, $"/api/Prints/{long.MaxValue}", Caller.Owner, owner);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
