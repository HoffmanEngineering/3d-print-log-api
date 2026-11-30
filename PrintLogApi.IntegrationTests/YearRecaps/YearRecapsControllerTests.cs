using System.Net;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class YearRecapsControllerTests : IClassFixture<YearRecapClockFactory>
{
    private readonly YearRecapClockFactory _factory;

    public YearRecapsControllerTests(YearRecapClockFactory factory)
    {
        _factory = factory;
        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int month, int day, int year = 2026) => new(year, month, day, 12, 0, 0, TimeSpan.Zero);

    private async Task<(User User, Printer Printer, List<Print> Prints)> UserWithPrintsAsync(params DateTimeOffset[] prints)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        var list = new List<Print>();
        for (var i = 0; i < prints.Length; i++)
        {
            list.Add(await CampaignTestData.PrintAsync(db, user.Id, printer.Id, prints[i], printSeconds: 3600 * (i + 1)));
        }
        return (user, printer, list);
    }

    private async Task AddImageAsync(long printId, long userId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var file = new Models.File { Id = Guid.NewGuid(), Path = $"prints/{Guid.NewGuid():N}.jpg", CreatedById = userId, UpdatedById = userId };
        db.Files.Add(file);
        db.PrintImages.Add(new PrintImage { PrintId = printId, FileId = file.Id, IsDefault = true, ContentType = "image/jpeg", CreatedById = userId, UpdatedById = userId });
        await db.SaveChangesAsync(Ct);
    }

    private HttpRequestMessage As(User user, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(User user, HttpMethod method, string url, object? body = null)
        => await _factory.CreateClient().SendAsync(As(user, method, url, body), Ct);

    private async Task<YearRecapDto> GetAsync(User user)
    {
        var response = await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<YearRecapDto>(Ct))!;
    }

    [Fact]
    public async Task Get_OtherUsersRecap_IsImpossible()
    {
        var (owner, _, _) = await UserWithPrintsAsync(At(3, 1));
        var (stranger, _, _) = await UserWithPrintsAsync();

        // The route has no user id: each caller only ever reads their own recap.
        Assert.Equal(1, (await GetAsync(owner)).Stats.PrintCount);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(stranger, HttpMethod.Get, "/api/YearRecaps/2026")).StatusCode);
    }

    [Fact]
    public async Task Get_Anonymous_Is401()
        => Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/YearRecaps/2026", Ct)).StatusCode);

    [Fact]
    public async Task Get_ComputesOnRequest_WhenMissing_ThenRateLimitedForAnHour()
    {
        var (user, printer, _) = await UserWithPrintsAsync(At(3, 1));

        var first = await GetAsync(user);
        Assert.Equal(1, first.Stats.PrintCount);
        Assert.False(first.IsFinal);
        Assert.Equal(YearRecapClockFactory.Pinned, first.ComputedAt);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, At(4, 1));
        }

        var second = await GetAsync(user);
        Assert.Equal(1, second.Stats.PrintCount);
        Assert.Equal(first.Version, second.Version);
    }

    [Fact]
    public async Task Get_RefreshesANonFinalRowOlderThanADay()
    {
        var (user, printer, _) = await UserWithPrintsAsync(At(3, 1));
        Assert.Equal(1, (await GetAsync(user)).Stats.PrintCount);
        using (var scope = _factory.Services.CreateScope())
        {
            await CampaignTestData.PrintAsync(scope.ServiceProvider.GetRequiredService<PrintLogContext>(), user.Id, printer.Id, At(4, 1));
        }

        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned.AddHours(23));
        Assert.Equal(1, (await GetAsync(user)).Stats.PrintCount);

        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned.AddHours(24));
        Assert.Equal(2, (await GetAsync(user)).Stats.PrintCount);
    }

    [Fact]
    public async Task Disabled_EveryRecapEndpointIs404_AndNothingIsComputed()
    {
        var (user, _, _) = await UserWithPrintsAsync(At(3, 1));
        using var disabled = _factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(c =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["YearRecap:Enabled"] = "false" })));
        var client = disabled.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(As(user, HttpMethod.Get, "/api/YearRecaps/2026"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(As(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = true }), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(As(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = (long?)null }), Ct)).StatusCode);

        using var scope = _factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecaps.AnyAsync(r => r.UserId == user.Id, Ct));
    }

    // The UI banner asks on prints-list and analytics visits: a user with no prints in the year
    // must cost an EXISTS query, not a calculator run, on every one of them.
    [Fact]
    public async Task Get_NoPrintsInYear_NeverRunsTheCalculator()
    {
        var (user, _, _) = await UserWithPrintsAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026")).StatusCode);

        Assert.False(_factory.CalculatorRuns.ContainsKey(user.Id));
    }

    // A print just outside the user's local year passes the padded EXISTS check, so the calculator
    // runs and finds nothing; the 404 is then rate limited like a hit.
    [Fact]
    public async Task Get_NothingInLocalYear_RunsTheCalculatorAtMostOncePerHour()
    {
        var (user, _, _) = await UserWithPrintsAsync(new DateTimeOffset(2025, 12, 31, 23, 0, 0, TimeSpan.Zero)); // Dec 31 17:00 in Chicago

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026")).StatusCode);

        Assert.Equal(1, _factory.CalculatorRuns.GetValueOrDefault(user.Id));
    }

    [Fact]
    public async Task Get_OtherYear_NotComputedOnRequest()
    {
        var (user, _, _) = await UserWithPrintsAsync(At(3, 1, 2025));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2025")).StatusCode);
    }

    [Fact]
    public async Task FeaturedPrint_Default_IsLongestSuccessWithImage()
    {
        var (user, _, prints) = await UserWithPrintsAsync(At(3, 1), At(4, 1), At(5, 1));
        await AddImageAsync(prints[0].Id, user.Id);
        await AddImageAsync(prints[1].Id, user.Id);

        var featured = (await GetAsync(user)).FeaturedPrint;

        Assert.NotNull(featured);
        Assert.Equal(prints[1].Id, featured.Id);
        Assert.True(featured.IsDefault);
        Assert.False(featured.IsPublic);
        Assert.StartsWith($"/api/Prints/{prints[1].Id}/image/", featured.ThumbnailUrl);
    }

    [Fact]
    public async Task FeaturedPrint_RejectsOtherUsersPrint_AndPrintOutsideYear()
    {
        var (user, printer, _) = await UserWithPrintsAsync(At(3, 1));
        var (_, _, theirs) = await UserWithPrintsAsync(At(3, 1));
        Print old;
        using (var scope = _factory.Services.CreateScope())
        {
            old = await CampaignTestData.PrintAsync(scope.ServiceProvider.GetRequiredService<PrintLogContext>(), user.Id, printer.Id, At(6, 1, 2025));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = theirs[0].Id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = old.Id })).StatusCode);
    }

    [Fact]
    public async Task FeaturedPrint_Change_BumpsVersion_Null_RestoresDefault()
    {
        var (user, _, prints) = await UserWithPrintsAsync(At(3, 1), At(4, 1));
        await AddImageAsync(prints[1].Id, user.Id);
        var before = await GetAsync(user);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = prints[0].Id })).StatusCode);
        var picked = await GetAsync(user);
        Assert.Equal(prints[0].Id, picked.FeaturedPrint!.Id);
        Assert.False(picked.FeaturedPrint.IsDefault);
        Assert.Null(picked.FeaturedPrint.ThumbnailUrl);
        Assert.Equal(before.Version + 1, picked.Version);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = (long?)null })).StatusCode);
        var reset = await GetAsync(user);
        Assert.Equal(prints[1].Id, reset.FeaturedPrint!.Id);
        Assert.True(reset.FeaturedPrint.IsDefault);
        Assert.Equal(before.Version + 2, reset.Version);
    }

    // Review Focus 3: a picked print that is later deleted falls back to the default.
    [Fact]
    public async Task FeaturedPrint_Deleted_FallsBackToDefault()
    {
        var (user, _, prints) = await UserWithPrintsAsync(At(3, 1), At(4, 1));
        await AddImageAsync(prints[0].Id, user.Id);
        await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = prints[1].Id });
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints.Where(p => p.Id == prints[1].Id).ExecuteDeleteAsync(Ct);
        }

        var featured = (await GetAsync(user)).FeaturedPrint;

        Assert.Equal(prints[0].Id, featured!.Id);
        Assert.True(featured.IsDefault);
    }

    [Fact]
    public async Task FeaturedPrint_WithoutRecap_404()
    {
        var (user, _, _) = await UserWithPrintsAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/featured-print", new { printId = (long?)null })).StatusCode);
    }

    [Fact]
    public async Task Visibility_On_CreatesSlug_Off_KeepsSlug_OnAgain_SameUrl()
    {
        var (user, _, _) = await UserWithPrintsAsync(At(3, 1));

        var on = await (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = true })).Content.ReadFromJsonAsync<RecapVisibilityDto>(Ct);
        Assert.Matches(@"^https://www\.3dprintlog\.test/recap/2026/[a-z0-9]{10}$", on!.PublicUrl);
        Assert.True((await GetAsync(user)).IsPublic);
        Assert.Equal(on.PublicUrl, (await GetAsync(user)).PublicUrl);

        var off = await (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = false })).Content.ReadFromJsonAsync<RecapVisibilityDto>(Ct);
        Assert.Null(off!.PublicUrl);
        var hidden = await GetAsync(user);
        Assert.False(hidden.IsPublic);
        Assert.Null(hidden.PublicUrl);

        var again = await (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = true })).Content.ReadFromJsonAsync<RecapVisibilityDto>(Ct);
        Assert.Equal(on.PublicUrl, again!.PublicUrl);
    }
}
