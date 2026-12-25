using System.Net;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// The project detail reads images and prints apart, and changing a project no longer reads
/// either just to find out whose it is.
/// </summary>
public class ProjectDetailQueryTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A project with two prints and three images, stored out of display order.</summary>
    private async Task<(Owner Owner, Guid ProjectId, int[] ImagesInOrder)> SeedAsync(
        Project.ProjectViewStatus view = Project.ProjectViewStatus.Public)
    {
        var owner = await OwnerAsync(factory);
        var projectId = await ProjectAsync(factory, owner, view, "Split project");
        await PrintAsync(factory, owner, projectId: projectId, seconds: 100);
        await PrintAsync(factory, owner, projectId: projectId, seconds: 250);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var images = new[] { 2, 0, 1 }.Select(order => new ProjectImage
        {
            ProjectId = projectId,
            DisplayOrder = order,
            IsDefault = order == 0,
            File = new Models.File
            {
                Path = $"split/{Guid.NewGuid():N}.webp",
                CreatedById = owner.User.Id,
                UpdatedById = owner.User.Id,
            },
            CreatedById = owner.User.Id,
            UpdatedById = owner.User.Id,
        }).ToList();
        db.ProjectImages.AddRange(images);
        await db.SaveChangesAsync(Ct);
        return (owner, projectId, images.OrderBy(i => i.DisplayOrder).Select(i => i.Id).ToArray());
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, User user, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        if (body != null) request.Content = JsonContent.Create(body, body.GetType());
        return _client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Detail_ReadsImagesAndUsageApart_AndTheTotalsStand()
    {
        var (owner, projectId, images) = await SeedAsync();

        factory.Commands.Clear();
        var body = await GetJsonAsync(_client, $"/api/Projects/{projectId}", Caller.Anonymous, owner);

        Assert.DoesNotContain(factory.Commands.Recorded, c =>
            c.Contains("\"ProjectImages\"", StringComparison.Ordinal) && c.Contains("\"PrintFilament\"", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Commands.Recorded, c => c.Contains("\"Files\"", StringComparison.Ordinal));

        Assert.Equal(images, body.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("id").GetInt32()));
        Assert.Equal(2, body.GetProperty("printCount").GetInt32());
        Assert.Equal(350, body.GetProperty("totalPrintTimeInSeconds").GetInt32());
        // Each print has a 12 g row and a 3 g row.
        Assert.Equal(30_000, body.GetProperty("totalFilamentWeightMg").GetInt64());
    }

    [Fact]
    public async Task ImageChanges_NeverReadThePrints()
    {
        var (owner, projectId, images) = await SeedAsync();

        factory.Commands.Clear();
        var reorder = await SendAsync(HttpMethod.Put, $"/api/Projects/{projectId}/images/reorder", owner.User, images.Reverse().ToArray());
        var setDefault = await SendAsync(HttpMethod.Post, $"/api/Projects/{projectId}/images/{images[2]}/set-as-default", owner.User);
        var delete = await SendAsync(HttpMethod.Delete, $"/api/Projects/{projectId}/images/{images[1]}", owner.User);

        Assert.All([reorder, setDefault, delete], r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.DoesNotContain(factory.Commands.Recorded, c => c.Contains("\"Prints\"", StringComparison.Ordinal));
    }

    /// <summary>Every write that now checks against the light row still turns others away.</summary>
    [Fact]
    public async Task Writes_ByAnotherUser_AreForbidden_AndOfAnUnknownProjectNotFound()
    {
        var (_, projectId, images) = await SeedAsync();
        var other = await OtherUserAsync(factory);

        foreach (var (id, expected) in new[] { (projectId, HttpStatusCode.Forbidden), (Guid.NewGuid(), HttpStatusCode.NotFound) })
        {
            using var upload = new HttpRequestMessage(HttpMethod.Post, $"/api/Projects/{id}/images")
            {
                Content = new MultipartFormDataContent { { new ByteArrayContent([1]), "file", "a.png" } },
            };
            upload.Headers.Add(TestAuthHandler.TestUserIdHeader, other.OAuthUserId);

            Assert.Equal(expected, (await SendAsync(HttpMethod.Put, $"/api/Projects/{id}", other, new { Id = id, Name = "Taken" })).StatusCode);
            Assert.Equal(expected, (await SendAsync(HttpMethod.Delete, $"/api/Projects/{id}", other)).StatusCode);
            Assert.Equal(expected, (await _client.SendAsync(upload, Ct)).StatusCode);
            Assert.Equal(expected, (await SendAsync(HttpMethod.Put, $"/api/Projects/{id}/images/reorder", other, images)).StatusCode);
            Assert.Equal(expected, (await SendAsync(HttpMethod.Post, $"/api/Projects/{id}/images/{images[0]}/set-as-default", other)).StatusCode);
            Assert.Equal(expected, (await SendAsync(HttpMethod.Delete, $"/api/Projects/{id}/images/{images[0]}", other)).StatusCode);
        }
    }
}
