using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Devices;
using PrintLogApi.IntegrationTests.Spoolman;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Services.Spoolman;
using PrintLogApi.Webhooks;
using PrintLogApi.Workspaces;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;
using PrintLogApi.IntegrationTests.Webhooks;
using PrintLogApi.Models.DTOs.Spoolman;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 12: a device token, a Spoolman connection and Home Assistant polling act in one
/// workspace: the grant's, the connection's, the caller's active one (spec section 6.7). Phase 0
/// pairs everything into the personal workspace; these tests move a grant or a connection into a
/// shared workspace directly, as Phase 1b's pairing will.
/// </summary>
public class IntegrationWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DeviceGrantApproval_SetsPersonalWorkspace()
    {
        var user = await _kit.NewUserAsync();

        var paired = await DeviceTestKit.PairAsync(_client, user.OAuthUserId);

        var grantId = paired.GetProperty("id").GetInt64();
        Assert.Equal(user.PersonalWorkspaceId, await _kit.WithDbAsync(db =>
            db.DeviceGrants.Where(g => g.Id == grantId).Select(g => g.WorkspaceId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task DeviceToken_RequestsUseTheGrantsWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalPrinter = await SeedPrinterAsync(member, member.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var paired = await DeviceTestKit.PairAsync(_client, member.OAuthUserId);
        var token = paired.GetProperty("token").GetString()!;

        Assert.Equal([personalPrinter], await DevicePrinterIdsAsync(token));

        await MoveGrantAsync(paired.GetProperty("id").GetInt64(), shared);

        Assert.Equal([sharedPrinter], await DevicePrinterIdsAsync(token));
    }

    [Fact]
    public async Task DeviceToken_WithDifferentXWorkspace_Returns404()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var token = (await DeviceTestKit.PairAsync(_client, member.OAuthUserId)).GetProperty("token").GetString()!;

        using var request = DeviceTestKit.WithDevice(new HttpRequestMessage(HttpMethod.Get, "/api/Printers/summary"), token);
        request.Headers.Add(WorkspaceHeader.Name, shared.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await _client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task BridgePrint_OnPrinterOutsideTheGrantsWorkspace_IsRefused()
    {
        // The member may log prints in the shared workspace from the web app, but their bridge
        // is paired into their personal workspace and reports only on printers there (spec 6.4).
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalPrinter = await SeedPrinterAsync(member, member.PersonalWorkspaceId);
        var token = (await DeviceTestKit.PairAsync(_client, member.OAuthUserId)).GetProperty("token").GetString()!;

        var refused = await _client.SendAsync(DeviceTestKit.PrintCreate(token, sharedPrinter), Ct);
        var allowed = await _client.SendAsync(DeviceTestKit.PrintCreate(token, personalPrinter), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        Assert.False(await _kit.WithDbAsync(db => db.Prints.AnyAsync(p => p.PrinterId == sharedPrinter, Ct)));
    }

    [Fact]
    public async Task Spoolman_BasicAuth_UsesConnectionsWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        await new SpoolmanTestSupport(factory.Services).SetProAsync(new User { Id = owner.Id }, true);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var personalSpool = await SeedSpoolAsync(owner, owner.PersonalWorkspaceId, $"Personal {Guid.NewGuid():N}");
        var sharedSpool = await SeedSpoolAsync(owner, shared, $"Shared {Guid.NewGuid():N}");

        SpoolmanConnectionCreatedDto connection;
        using (var scope = factory.Services.CreateScope())
        {
            connection = (await scope.ServiceProvider.GetRequiredService<ISpoolmanConnectionService>()
                .CreateAsync(owner.Id, personalPrinter, "https://api.3dprintlog.test", Ct))!;
        }

        Assert.Contains(personalSpool, await SpoolmanSpoolsAsync(connection.Secret!));

        // Phase 1b connects Spoolman in a shared workspace; move this one there directly.
        await _kit.WithDbAsync(db => db.SpoolmanConnections.Where(c => c.Id == connection.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.WorkspaceId, shared), Ct));
        await InvalidateSpoolmanCredentialsAsync(connection.Id);

        var listed = await SpoolmanSpoolsAsync(connection.Secret!);
        Assert.Contains(sharedSpool, listed);
        Assert.DoesNotContain(personalSpool, listed);
    }

    [Fact]
    public async Task SyncSnapshot_ScopedToActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalPrinter = await SeedPrinterAsync(member, member.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);

        Assert.Equal([personalPrinter], await SnapshotPrinterIdsAsync(member, workspaceId: null));
        Assert.Equal([sharedPrinter], await SnapshotPrinterIdsAsync(member, shared));
    }

    private async Task<List<long>> DevicePrinterIdsAsync(string token)
    {
        using var request = DeviceTestKit.WithDevice(new HttpRequestMessage(HttpMethod.Get, "/api/Printers/summary?pageSize=100"), token);
        var response = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<PagedList<PrinterSummarySimpleDto>>(Ct);
        return page!.Items.Select(p => p.Id).ToList();
    }

    private async Task MoveGrantAsync(long grantId, long workspaceId) =>
        await _kit.WithDbAsync(db => db.DeviceGrants.Where(g => g.Id == grantId)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.WorkspaceId, workspaceId), Ct));

    private async Task InvalidateSpoolmanCredentialsAsync(Guid connectionId)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISpoolmanCredentialCache>()
            .InvalidateConnectionsAsync(scope.ServiceProvider.GetRequiredService<PrintLogContext>(), [connectionId]);
    }

    private async Task<string> SpoolmanSpoolsAsync(string secret)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/spoolman/api/v1/spool");
        request.Headers.Authorization = SpoolmanTestSupport.Basic(secret);
        var response = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<List<long>> SnapshotPrinterIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/sync/snapshot", workspaceId: workspaceId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var snapshot = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        return snapshot.GetProperty("printers").EnumerateArray().Select(p => p.GetProperty("id").GetInt64()).ToList();
    }

    private Task<long> SeedPrinterAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var printer = new Printer { Name = $"Seeded {Guid.NewGuid():N}"[..20], Make = "Voron", Model = "2.4", UserId = owner.Id, WorkspaceId = workspaceId, IsActive = true, CategoryNickname = "FDM" };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    });

    private Task<string> SeedSpoolAsync(TestUser owner, long workspaceId, string name) => _kit.WithDbAsync(async db =>
    {
        db.Filaments.Add(new Filament
        {
            Id = Guid.NewGuid(),
            Brand = "Polymaker",
            DisplayName = name,
            ColorName = "Black",
            MaterialType = "PLA",
            MaterialCategoryNickname = "filament",
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
            Source = Filament.SourceMeasurement.Weight,
            IsActive = true,
            SpoolNumber = Random.Shared.Next(100_000, 900_000),
            CreatedById = owner.Id,
            UpdatedById = owner.Id,
            WorkspaceId = workspaceId,
        });
        await db.SaveChangesAsync(Ct);
        return name;
    });
}

/// <summary>Task 12: an outbound webhook fires for events in its own workspace (spec section 7.3).</summary>
public class WebhookWorkspaceTests(WebhookTestFactory factory) : IClassFixture<WebhookTestFactory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Webhook_FiresOnlyForSubscriptionsInThePrintsWorkspace()
    {
        factory.DiscardPending();
        var owner = await factory.CreateUserAsync(pro: true);
        var personalHost = $"ws-personal-{Guid.NewGuid():N}.example.test";
        var sharedHost = $"ws-shared-{Guid.NewGuid():N}.example.test";
        await SubscribeAsync(owner, personalHost);
        var sharedSubscriptionId = await SubscribeAsync(owner, sharedHost);

        long sharedPrintId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var shared = new Workspace { Kind = WorkspaceKind.Shared, Name = "Farm", CreatedById = owner.Id, CreatedDate = DateTime.UtcNow };
            db.Workspaces.Add(shared);
            db.Memberships.Add(new Membership { Workspace = shared, UserId = owner.Id, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);

            // Phase 1b adds webhooks in a shared workspace; move one there directly.
            await db.WebhookSubscriptions.Where(w => w.Id == sharedSubscriptionId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.WorkspaceId, shared.Id), Ct);

            var printer = new Printer { Name = "Farm printer", Make = "Voron", Model = "2.4", UserId = owner.Id, WorkspaceId = shared.Id, IsActive = true };
            db.Printers.Add(printer);
            await db.SaveChangesAsync(Ct);
            var print = new Print
            {
                Title = "Farm print",
                PrinterId = printer.Id,
                Status = Print.PrintStatus.Success,
                ViewStatus = Print.PrintViewStatus.Private,
                StartDate = DateTimeOffset.UtcNow.AddHours(-1),
                CreatedById = owner.Id,
                UpdatedById = owner.Id,
            };
            db.Prints.Add(print);
            await db.SaveChangesAsync(Ct);
            sharedPrintId = print.Id;
        }

        var queue = factory.Services.GetRequiredService<WebhookEventQueue>();
        Assert.True(queue.TryWrite(new WebhookEvent($"evt_{Guid.NewGuid():N}", WebhookEventTypes.PrintFinished, owner.Id, sharedPrintId, DateTimeOffset.UtcNow)));
        await factory.DeliverPendingAsync(Ct);

        Assert.Single(factory.Receiver.Received(sharedHost));
        Assert.Empty(factory.Receiver.Received(personalHost));
    }

    private async Task<Guid> SubscribeAsync(User user, string host)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/Webhooks") { Content = JsonContent.Create(new { url = $"https://{host}/hook" }) };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        var response = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }
}
