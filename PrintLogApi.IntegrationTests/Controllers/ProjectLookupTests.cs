using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>GET /api/Projects/lookup: the project list a picker needs, without reading any print.</summary>
public class ProjectLookupTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Four projects, touched in an order that differs from the order they were made in.</summary>
    private async Task<Owner> SeedAsync()
    {
        var owner = await OwnerAsync(factory);
        var voron = await ProjectAsync(factory, owner, Project.ProjectViewStatus.Private, "Voron build");
        await ProjectAsync(factory, owner, Project.ProjectViewStatus.Public, "Planter");
        var done = await ProjectAsync(factory, owner, Project.ProjectViewStatus.Private, "Voron spares");
        await ProjectAsync(factory, owner, Project.ProjectViewStatus.Unlisted, "Lamp");
        await PrintAsync(factory, owner, projectId: voron);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        await db.Projects.Where(p => p.Id == done).ExecuteUpdateAsync(
            s => s.SetProperty(p => p.Status, Project.ProjectStatus.Complete).SetProperty(p => p.Reference, "PO-17"), Ct);
        await db.Projects.Where(p => p.Id == voron).ExecuteUpdateAsync(
            s => s.SetProperty(p => p.UpdatedDate, DateTime.UtcNow.AddDays(1)), Ct);
        return owner;
    }

    private static List<(string? Id, string? Name, string? Reference, int Status)> Rows(JsonElement page) =>
        page.GetProperty("items").EnumerateArray()
            .Select(p => (p.GetProperty("id").GetString(), p.GetProperty("name").GetString(),
                p.GetProperty("reference").GetString(), p.GetProperty("status").GetInt32()))
            .ToList();

    [Theory]
    [InlineData("", 4)]
    [InlineData("&status=1&sortBy=updatedDate", 3)]
    [InlineData("&search=Voron", 2)]
    [InlineData("&search=PO-17", 1)]
    [InlineData("&sortBy=createdDate", 4)]
    [InlineData("&search=nothing-like-this", 0)]
    public async Task ListsTheSameProjectsAsTheSummaries_InTheSameOrder(string query, int expected)
    {
        var owner = await SeedAsync();
        await OwnerWithAProjectAsync();

        var lookup = await GetJsonAsync(_client, $"/api/Projects/lookup?PageNumber=1&PageSize=25{query}", Caller.Owner, owner);
        var summaries = await GetJsonAsync(_client, $"/api/Projects?pageNumber=1&pageSize=25{query}", Caller.Owner, owner);

        Assert.Equal(expected, Rows(lookup).Count);
        Assert.Equal(Rows(summaries), Rows(lookup));
        Assert.Equal(summaries.GetProperty("paging").ToString(), lookup.GetProperty("paging").ToString());
    }

    [Fact]
    public async Task Pages()
    {
        var owner = await SeedAsync();

        var first = await GetJsonAsync(_client, "/api/Projects/lookup?PageNumber=1&PageSize=3", Caller.Owner, owner);
        var second = await GetJsonAsync(_client, "/api/Projects/lookup?PageNumber=2&PageSize=3", Caller.Owner, owner);

        Assert.Equal(3, Rows(first).Count);
        Assert.Equal(4, Rows(first).Concat(Rows(second)).Select(r => r.Id).Distinct().Count());
        Assert.Equal(4, second.GetProperty("paging").GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task ReadsNoPrints()
    {
        var owner = await SeedAsync();
        factory.Commands.Clear();

        await GetJsonAsync(_client, "/api/Projects/lookup?PageNumber=1&PageSize=25", Caller.Owner, owner);

        var reads = factory.Commands.Recorded.Where(c => c.Contains("\"Projects\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, reads.Count); // the count and the page
        Assert.DoesNotContain(factory.Commands.Recorded, c =>
            c.Contains("\"Prints\"", StringComparison.Ordinal)
            || c.Contains("\"PrintFilament\"", StringComparison.Ordinal)
            || c.Contains("\"ProjectImages\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NeedsASignedInUser()
    {
        var owner = await SeedAsync();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await GetAsync(_client, "/api/Projects/lookup", Caller.Anonymous, owner)).StatusCode);
    }

    /// <summary>Someone else's project, which must never show.</summary>
    private async Task OwnerWithAProjectAsync() =>
        await ProjectAsync(factory, await OwnerAsync(factory), Project.ProjectViewStatus.Public, "Voron of someone else");
}
