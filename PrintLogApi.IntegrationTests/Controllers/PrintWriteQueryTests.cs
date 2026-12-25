using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// The print writes check who may edit from the print's own row, and leave loading the whole print
/// (images, comments, usage, spools) to the code that changes it. Each used to load it once more
/// just for the check.
/// </summary>
public class PrintWriteQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One per load of the whole print: nothing else on these paths reads the comments.</summary>
    private int FullLoads => factory.Commands.Recorded.Count(sql => sql.Contains("\"PrintComments\"", StringComparison.Ordinal));

    private static HttpRequestMessage Request(HttpMethod method, string url, User user, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        return request;
    }

    [Fact]
    public async Task Put_LoadsThePrintToChangeItAndToReturnIt_AndNoMore()
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner);
        factory.Commands.Clear();

        var response = await _client.SendAsync(Request(HttpMethod.Put, $"/api/Prints/{print.Id}", owner.User, new
        {
            id = print.Id,
            title = "Renamed",
            printerId = owner.Printer.Id,
            status = 3,
            viewStatus = 1,
            filamentUsage = Array.Empty<object>(),
        }), Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        Assert.Equal("Renamed", JsonDocument.Parse(body).RootElement.GetProperty("title").GetString());
        Assert.Equal(2, FullLoads);
    }

    [Fact]
    public async Task PutStatus_LoadsThePrintOnce_AndReturnsItInFullWithTheNewStatus()
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner);
        factory.Commands.Clear();

        var response = await _client.SendAsync(
            Request(HttpMethod.Put, $"/api/Prints/{print.Id}/status/{(int)Print.PrintStatus.Failed}", owner.User), Ct);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal((int)Print.PrintStatus.Failed, body.GetProperty("status").GetInt32());
        // The access check's print has no navigations; the response must not come from it.
        Assert.Equal(2, body.GetProperty("filamentUsage").GetArrayLength());
        Assert.Equal(1, FullLoads);
    }

    [Fact]
    public async Task SetDefaultImage_NeverLoadsTheWholePrint_AndMovesTheDefault()
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner);
        var (first, second) = await AddImagesAsync(print, owner.User);
        factory.Commands.Clear();

        var response = await _client.SendAsync(
            Request(HttpMethod.Post, $"/api/Prints/{print.Id}/image/{second}/set-as-default", owner.User), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, FullLoads);
        using var scope = factory.Services.CreateScope();
        var defaults = await scope.ServiceProvider.GetRequiredService<PrintLogContext>().PrintImages
            .Where(i => i.PrintId == print.Id).ToDictionaryAsync(i => i.Id, i => i.IsDefault, Ct);
        Assert.False(defaults[first]);
        Assert.True(defaults[second]);
    }

    [Fact]
    public async Task SetDefaultImage_AnImageOfAnotherPrintIsNotFound()
    {
        var owner = await OwnerAsync(factory);
        var print = await PrintAsync(factory, owner);
        var (_, foreign) = await AddImagesAsync(await PrintAsync(factory, owner), owner.User);

        var response = await _client.SendAsync(
            Request(HttpMethod.Post, $"/api/Prints/{print.Id}/image/{foreign}/set-as-default", owner.User), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("PUT", "status/3")]
    [InlineData("POST", "image/{image}/set-as-default")]
    public async Task AnotherUser_IsForbidden(string method, string path)
    {
        var owner = await OwnerAsync(factory);
        var other = await OtherUserAsync(factory);
        var print = await PrintAsync(factory, owner);
        var (_, image) = await AddImagesAsync(print, owner.User);

        var response = await _client.SendAsync(
            Request(new HttpMethod(method), $"/api/Prints/{print.Id}/{path.Replace("{image}", image.ToString())}", other), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<(int First, int Second)> AddImagesAsync(Print print, User user)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        PrintImage Image(int order) => new()
        {
            PrintId = print.Id,
            IsDefault = order == 0,
            DisplayOrder = order,
            ContentType = "image/png",
            File = new Models.File { Id = Guid.NewGuid(), Path = $"{Guid.NewGuid():N}.png", CreatedById = user.Id, UpdatedById = user.Id },
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
        var first = Image(0);
        var second = Image(1);
        db.PrintImages.AddRange(first, second);
        await db.SaveChangesAsync(Ct);
        return (first.Id, second.Id);
    }
}
