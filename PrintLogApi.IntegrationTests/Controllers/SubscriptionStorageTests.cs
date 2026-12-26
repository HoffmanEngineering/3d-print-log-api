using System.Text.Json.Nodes;
using PrintLogApi.IntegrationTests.Sync;
using Xunit;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// The web app asks for the plan on every page load, but shows the storage used in one place.
/// Adding that up reads the size of every file and image the user has, so it can be left out.
/// </summary>
public class SubscriptionStorageTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool AddsUpFiles(string command) =>
        command.Contains("PrintAttachments", StringComparison.Ordinal)
        || command.Contains("FilamentImages", StringComparison.Ordinal)
        || command.Contains("PrinterImages", StringComparison.Ordinal);

    private async Task<(JsonObject Body, int StorageReads)> GetAsync(Models.User user, string query)
    {
        factory.Commands.Clear();
        var response = await _client.SendAsync(factory.Get(user, $"/api/Subscription/me{query}"), Ct);
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
        return (body, factory.Commands.Recorded.Count(AddsUpFiles));
    }

    [Fact]
    public async Task IncludeStorageFalse_LeavesOutTheTotal_AndDoesNotAddItUp()
    {
        var user = await factory.CreateUserAsync();

        var (full, fullReads) = await GetAsync(user, "");
        var (light, lightReads) = await GetAsync(user, "?includeStorage=false");

        // The default keeps the answer older clients rely on.
        Assert.Equal(0, full["usedFileStorageBytes"]!.GetValue<long>());
        Assert.Equal(3, fullReads);

        Assert.True(light.ContainsKey("usedFileStorageBytes"));
        Assert.Null(light["usedFileStorageBytes"]);
        Assert.Equal(0, lightReads);

        // Everything else is the same: ads, limits and the plan depend on it.
        full.Remove("usedFileStorageBytes");
        light.Remove("usedFileStorageBytes");
        Assert.Equal(full.ToJsonString(), light.ToJsonString());
    }
}
