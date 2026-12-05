using System.Net.Http.Json;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Services;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Cached lists of workspace data carry the workspace's version and the reader's: a write by any
/// member bumps the first, a change to the reader's own settings (units, currency) the second.
/// </summary>
public class WorkspaceCacheVersionTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ICacheVersionService Versions => _factory.Services.GetRequiredService<ICacheVersionService>();

    [Fact]
    public void InvalidateWorkspaceCache_ChangesVersion()
    {
        var workspaceId = Random.Shared.NextInt64(1_000_000, 2_000_000);
        var before = Versions.GetWorkspaceCacheVersion(workspaceId);
        var other = Versions.GetWorkspaceCacheVersion(workspaceId + 1);

        Versions.InvalidateWorkspaceCache(workspaceId);

        Assert.NotEqual(before, Versions.GetWorkspaceCacheVersion(workspaceId));
        Assert.Equal(other, Versions.GetWorkspaceCacheVersion(workspaceId + 1));
        Assert.Equal(Versions.GetWorkspaceCacheVersion(workspaceId), Versions.GetWorkspaceCacheVersion(workspaceId));
    }

    [Fact]
    public async Task PrinterSummary_AfterPrinterEditInSameWorkspace_IsFresh()
    {
        var user = await NewUserAsync();
        var printer = await AddPrinterDirectlyAsync(user, "Before edit");
        Assert.Contains("Before edit", await GetAsync(user, "/api/Printers/summary"));

        using var put = Request(user, HttpMethod.Put, $"/api/Printers/{printer}");
        put.Content = JsonContent.Create(new AddPrinterDTO { Id = printer, Name = "After edit", Make = "Make", Model = "Model", IsActive = true });
        (await _client.SendAsync(put, Ct)).EnsureSuccessStatusCode();

        Assert.Contains("After edit", await GetAsync(user, "/api/Printers/summary"));
    }

    [Fact]
    public async Task PrinterSummary_AfterWorkspaceInvalidation_IsFresh()
    {
        var user = await NewUserAsync();
        await AddPrinterDirectlyAsync(user, "First printer");
        Assert.DoesNotContain("Second printer", await GetAsync(user, "/api/Printers/summary"));

        // Written behind the cache, as another member's write would be from the reader's side.
        await AddPrinterDirectlyAsync(user, "Second printer");
        Assert.DoesNotContain("Second printer", await GetAsync(user, "/api/Printers/summary"));
        Versions.InvalidateWorkspaceCache(user.WorkspaceId);

        Assert.Contains("Second printer", await GetAsync(user, "/api/Printers/summary"));
    }

    [Fact]
    public async Task PrintSummary_AfterUserSettingChange_IsFresh()
    {
        var user = await NewUserAsync();
        var printer = await AddPrinterDirectlyAsync(user, "Printer");
        await AddPrintDirectlyAsync(user, printer, "First print");
        Assert.DoesNotContain("Second print", await GetAsync(user, "/api/Prints/summary"));

        await AddPrintDirectlyAsync(user, printer, "Second print");
        // What a settings change does.
        Versions.InvalidateUserCache(user.Id);

        Assert.Contains("Second print", await GetAsync(user, "/api/Prints/summary"));
    }

    [Fact]
    public async Task PrintSummary_AfterWorkspaceInvalidation_IsFresh()
    {
        var user = await NewUserAsync();
        var printer = await AddPrinterDirectlyAsync(user, "Printer");
        await AddPrintDirectlyAsync(user, printer, "First print");
        Assert.DoesNotContain("Second print", await GetAsync(user, "/api/Prints/summary"));

        await AddPrintDirectlyAsync(user, printer, "Second print");
        Assert.DoesNotContain("Second print", await GetAsync(user, "/api/Prints/summary"));
        Versions.InvalidateWorkspaceCache(user.WorkspaceId);

        Assert.Contains("Second print", await GetAsync(user, "/api/Prints/summary"));
    }

    private sealed record TestUser(long Id, string OAuthUserId, long WorkspaceId);

    private async Task<TestUser> NewUserAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-cache-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        var workspace = PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);
        return new TestUser(user.Id, user.OAuthUserId, workspace.Id);
    }

    private async Task<long> AddPrinterDirectlyAsync(TestUser user, string name)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var printer = new Printer { Name = name, IsActive = true, UserId = user.Id, WorkspaceId = user.WorkspaceId };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    }

    private async Task AddPrintDirectlyAsync(TestUser user, long printerId, string title)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        db.Prints.Add(new Print
        {
            Title = title,
            PrinterId = printerId,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            StartDate = DateTimeOffset.UtcNow,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        });
        await db.SaveChangesAsync(Ct);
    }

    private static HttpRequestMessage Request(TestUser user, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        return request;
    }

    private async Task<string> GetAsync(TestUser user, string url)
    {
        using var request = Request(user, HttpMethod.Get, url);
        var response = await _client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
