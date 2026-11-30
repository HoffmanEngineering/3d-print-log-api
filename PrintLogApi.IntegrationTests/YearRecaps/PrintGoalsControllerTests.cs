using System.Net;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class PrintGoalsControllerTests : IClassFixture<YearRecapClockFactory>
{
    private readonly YearRecapClockFactory _factory;

    public PrintGoalsControllerTests(YearRecapClockFactory factory)
    {
        _factory = factory;
        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<User> UserAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await EmailTestData.CreateUserAsync(scope.ServiceProvider.GetRequiredService<PrintLogContext>());
    }

    private async Task<HttpResponseMessage> SendAsync(User user, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await _factory.CreateClient().SendAsync(request, Ct);
    }

    private async Task<List<PrintGoalDto>> ListAsync(User user, int year)
    {
        var response = await SendAsync(user, HttpMethod.Get, $"/api/PrintGoals/{year}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<PrintGoalDto>>(Ct))!;
    }

    [Fact]
    public async Task Put_Upserts_OnePerMetric()
    {
        var user = await UserAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2027", new { metric = 1, target = 100 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2027", new { metric = 1, target = 150 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2027", new { metric = 3, target = 95.5 })).StatusCode);

        var goals = await ListAsync(user, 2027);
        Assert.Equal([new PrintGoalDto(PrintGoalMetric.Prints, 150, 0), new PrintGoalDto(PrintGoalMetric.SuccessRate, 95.5m, 0)], goals);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(user, HttpMethod.Delete, "/api/PrintGoals/2027?metric=1")).StatusCode);
        Assert.Equal([PrintGoalMetric.SuccessRate], (await ListAsync(user, 2027)).Select(g => g.Metric));
    }

    [Theory]
    [InlineData(2027, 1, 0)]
    [InlineData(2027, 1, 100_001)]
    [InlineData(2027, 2, 100_001)]
    [InlineData(2027, 3, 101)]
    [InlineData(2027, 9, 10)]
    [InlineData(2025, 1, 10)]
    [InlineData(2028, 1, 10)]
    [InlineData(2027, 1, 10.5)]
    [InlineData(2027, 2, 99.25)]
    public async Task Put_RejectsOutOfRange(int year, int metric, decimal target)
    {
        var user = await UserAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(user, HttpMethod.Put, $"/api/PrintGoals/{year}", new { metric, target })).StatusCode);
        Assert.Empty(await ListAsync(user, year));
    }

    [Theory]
    [InlineData(2026, 1, 1)]
    [InlineData(2026, 2, 100_000)]
    [InlineData(2027, 3, 100)]
    public async Task Put_AcceptsBounds(int year, int metric, decimal target)
    {
        var user = await UserAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(user, HttpMethod.Put, $"/api/PrintGoals/{year}", new { metric, target })).StatusCode);
    }

    [Fact]
    public async Task Current_ReflectsYearToDate()
    {
        var user = await UserAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var printer = await CampaignTestData.PrinterAsync(db, user.Id);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2025, 12, 1, 12, 0, 0, TimeSpan.Zero), printSeconds: 7200);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), printSeconds: 7200);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero), printSeconds: 3600, status: Print.PrintStatus.Failed);
        }

        await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2026", new { metric = 1, target = 10 });
        await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2026", new { metric = 2, target = 10 });
        await SendAsync(user, HttpMethod.Put, "/api/PrintGoals/2026", new { metric = 3, target = 90 });

        var goals = await ListAsync(user, 2026);

        Assert.Equal(2, goals.Single(g => g.Metric == PrintGoalMetric.Prints).Current);
        Assert.Equal(3, goals.Single(g => g.Metric == PrintGoalMetric.Hours).Current);
        Assert.Equal(50, goals.Single(g => g.Metric == PrintGoalMetric.SuccessRate).Current);
    }
}
