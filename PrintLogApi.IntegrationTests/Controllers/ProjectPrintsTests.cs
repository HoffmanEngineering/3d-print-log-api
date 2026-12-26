using System.Net;
using System.Text.Json;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;
using static PrintLogApi.Models.Print;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// <c>GET /api/Projects/{id}/prints</c>: the project page's prints from the project's id alone, so
/// the page can ask for them beside the project instead of after it.
/// </summary>
public class ProjectPrintsTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>One public, one unlisted and one private print in the project, and a public one outside it.</summary>
    private async Task<(Owner Owner, Guid ProjectId)> SeedAsync(Project.ProjectViewStatus view)
    {
        var owner = await OwnerAsync(factory);
        var projectId = await ProjectAsync(factory, owner, view, "Prints by project");
        var day = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        await PrintAsync(factory, owner, PrintViewStatus.Public, projectId, start: day, title: "Public one");
        await PrintAsync(factory, owner, PrintViewStatus.Unlisted, projectId, start: day.AddDays(1), title: "Unlisted one");
        await PrintAsync(factory, owner, PrintViewStatus.Private, projectId, start: day.AddDays(2), title: "Private one");
        await PrintAsync(factory, owner, PrintViewStatus.Public, start: day.AddDays(3), title: "Elsewhere");
        return (owner, projectId);
    }

    private static string[] Titles(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("title").GetString()!).ToArray();

    [Fact]
    public async Task TheOwner_GetsEveryPrintInTheProject_NewestFirst()
    {
        var (owner, projectId) = await SeedAsync(Project.ProjectViewStatus.Private);

        var page = await GetJsonAsync(_client, $"/api/Projects/{projectId}/prints?PageSize=100", Caller.Owner, owner);

        Assert.Equal(["Private one", "Unlisted one", "Public one"], Titles(page));
    }

    [Theory]
    [InlineData(Project.ProjectViewStatus.Public, Caller.Anonymous)]
    [InlineData(Project.ProjectViewStatus.Public, Caller.OtherUser)]
    [InlineData(Project.ProjectViewStatus.Unlisted, Caller.Anonymous)]
    public async Task AVisitor_GetsThePublicPrintsOnly_ExactlyAsTheSummaryListsThem(Project.ProjectViewStatus view, Caller caller)
    {
        var (owner, projectId) = await SeedAsync(view);
        var other = await OtherUserAsync(factory);

        var page = await GetJsonAsync(_client, $"/api/Projects/{projectId}/prints?PageSize=100", caller, owner, other);
        var summary = await GetJsonAsync(
            _client,
            $"/api/Prints/summary?PageSize=100&SortColumn=2&SortDirection=2&userId={owner.User.Id}&filterByProjectId={projectId}",
            caller, owner, other);

        Assert.Equal(["Public one"], Titles(page));
        Assert.Equal(summary.GetRawText(), page.GetRawText());
    }

    [Fact]
    public async Task APrivateProject_IsForbiddenToOthers_AndAnUnknownOneNotFound()
    {
        var (owner, projectId) = await SeedAsync(Project.ProjectViewStatus.Private);
        var other = await OtherUserAsync(factory);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(_client, $"/api/Projects/{projectId}/prints", Caller.OtherUser, owner, other)).StatusCode);
        var anonymous = await GetAsync(_client, $"/api/Projects/{projectId}/prints", Caller.Anonymous, owner);
        Assert.Contains(anonymous.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(_client, $"/api/Projects/{Guid.NewGuid()}/prints", Caller.Owner, owner)).StatusCode);
    }
}
