using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Models.DTOs.Printer;
using PrintLogApi.Models.DTOs.Project;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// The regression net for the workspaces refactor (Phase 0): one account must never read or change
/// another account's data. Written against the pre-workspaces code, and it must stay green through
/// every step of the refactor.
///
/// <para>The sweep calls every routed endpoint as a signed-in stranger, with the victim's ids in
/// the route, and fails if any response contains the victim's marker. Anonymous endpoints are
/// included: the victim's data is all private, so no endpoint has a reason to show it. Endpoints
/// behind other schemes (device tokens, API keys, Spoolman basic auth, MCP bearer) answer 401 here;
/// their own suites cover them (MCP: <c>PrinterToolsTests.GetPrinter_ForeignId_IsNotFound</c> and
/// its siblings).</para>
///
/// <para>A new route parameter needs an entry in <see cref="ValueFor"/>; the sweep fails naming it
/// until it has one.</para>
/// </summary>
public class CrossTenantIsolationTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Regex Parameter = new(@"\{\*{0,2}(?<name>[A-Za-z]+)(?<rest>[^}]*)\}", RegexOptions.Compiled);

    // Not JSON API surfaces: documentation, health, the MCP transport, OpenAPI.
    private static readonly string[] ExemptPrefixes = ["mcp", "health", "swagger", "openapi", "docs", "api/docs"];

    // ---- The sweep ----

    [Fact]
    public async Task EveryAuthenticatedEndpoint_NeverReturnsTheVictimsData()
    {
        var victim = await SeedVictimAsync();
        var attacker = await SeedAttackerAsync();

        var (leaks, unmapped) = await SweepAsync(victim, attacker);

        Assert.True(unmapped.Count == 0, "Route parameters without a mapping:\n" + string.Join("\n", unmapped));
        Assert.True(leaks.Count == 0, "Responses containing the victim's data:\n" + string.Join("\n", leaks));
    }

    /// <summary>
    /// The control for the sweep above: the same reads sent by the victim do return the marker. If
    /// authentication, the seeding or the route mapping broke, the stranger's sweep would pass
    /// having proved nothing.
    /// </summary>
    [Fact]
    public async Task TheSameReads_SentByTheVictim_DoReturnTheirData()
    {
        var victim = await SeedVictimAsync();

        var (own, _) = await SweepAsync(victim, new Attacker(victim.OAuthUserId, victim.UserId, victim.PrinterId), readsOnly: true);

        foreach (var url in new[]
                 {
                     $"/api/Printers/{victim.PrinterId}", $"/api/Prints/{victim.PrintId}", $"/api/Prints/{victim.PrintId}/files",
                     $"/api/Filaments/{victim.FilamentId}", $"/api/Projects/{victim.ProjectId}", "/api/Prints/summary",
                 })
        {
            Assert.Contains(own, line => line.StartsWith($"GET {url} (", StringComparison.OrdinalIgnoreCase));
        }
        Assert.True(own.Count >= 30, $"Only {own.Count} reads returned the victim's own data:\n" + string.Join("\n", own));
    }

    [Fact]
    public async Task EveryAuthenticatedEndpoint_LeavesTheVictimsRowsUnchanged()
    {
        var victim = await SeedVictimAsync();
        var attacker = await SeedAttackerAsync();
        var before = await SnapshotAsync(victim);

        await SweepAsync(victim, attacker);

        Assert.Equal(before, await SnapshotAsync(victim));
    }

    // ---- Targeted writes with valid bodies (today's status codes; Phase 0 keeps them) ----

    [Fact]
    public async Task PutPrinter_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Put, $"/api/Printers/{victim.PrinterId}",
            new AddPrinterDTO { Id = victim.PrinterId, Name = "taken", IsActive = true });
    }

    [Fact]
    public async Task DeletePrinter_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Delete, $"/api/Printers/{victim.PrinterId}");
    }

    [Fact]
    public async Task PutPrint_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Put, $"/api/Prints/{victim.PrintId}",
            new PutPrintDetailDto
            {
                Id = victim.PrintId,
                Title = "taken",
                PrinterId = victim.PrinterId,
                Status = Print.PrintStatus.Success,
                ViewStatus = Print.PrintViewStatus.Public,
            });
    }

    [Fact]
    public async Task DeletePrint_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Delete, $"/api/Prints/{victim.PrintId}");
    }

    [Fact]
    public async Task PutFilament_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Put, $"/api/Filaments/{victim.FilamentId}",
            new FilamentDetailDto
            {
                Id = victim.FilamentId,
                DisplayName = "taken",
                MaterialType = "PLA",
                MaterialCategoryNickname = "filament",
                ColorHex = "000000",
                DiameterMm = 1.75,
                InitialNominalWeightMg = 1_000_000,
                MaterialDensityGramPerCubicCm = 1.24,
                IsActive = true,
            });
    }

    [Fact]
    public async Task AdjustFilament_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Post, $"/api/Filaments/{victim.FilamentId}/adjustments",
            new AdjustFilamentRemainingDto { Source = "weight", Delta = -500, Notes = "taken" });
    }

    [Fact]
    public async Task PutProject_OfAnotherUser_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Put, $"/api/Projects/{victim.ProjectId}",
            new PutProjectDto
            {
                Id = victim.ProjectId,
                Name = "taken",
                Status = Project.ProjectStatus.Complete,
                ViewStatus = Project.ProjectViewStatus.Public,
            });
    }

    [Fact]
    public async Task AddPrint_OnAnotherUsersPrinter_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Post, "/api/Prints",
            NewPrint(victim.PrinterId));
    }

    [Fact]
    public async Task AddPrint_WithAnotherUsersSpool_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        var body = NewPrint(attacker.PrinterId);
        body.FilamentUsage = [new PrintFilamentSummaryDto { Filament = new FilamentSummaryDto { Id = victim.FilamentId }, AmountMg = 1_000 }];
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Post, "/api/Prints", body);
    }

    [Fact]
    public async Task AddPrint_IntoAnotherUsersProject_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        var body = NewPrint(attacker.PrinterId);
        body.ProjectId = victim.ProjectId;
        var before = await SnapshotAsync(victim);

        // Today PrintService.AddPrint throws DoesNotExistException for a project the caller does
        // not own and nothing catches it (a 500 in production; TestServer rethrows it). Refused
        // either way; Phase 0 keeps the behavior, and the 500 is a pre-existing bug.
        await Assert.ThrowsAsync<PrintLogApi.Exceptions.DoesNotExistException>(
            () => SendAsync(attacker, HttpMethod.Post, "/api/Prints", body));
        Assert.Equal(before, await SnapshotAsync(victim));
    }

    [Fact]
    public async Task LoadAnotherUsersSpool_IsRefused()
    {
        var (victim, attacker) = await SeedBothAsync();
        await AssertRefusedAndUnchangedAsync(victim, attacker, HttpMethod.Put, $"/api/Printers/{attacker.PrinterId}/slots/0",
            new LoadPrinterSlotDto { FilamentId = victim.FilamentId });
        await AssertSpoolNotLoadedOnAsync(attacker.PrinterId, victim.FilamentId);
    }

    /// <summary>
    /// Writes the sweep cannot vouch for, because its empty body is refused before any ownership
    /// check. Each is sent by the stranger, then unchanged by the owner, whose success shows that it
    /// was the owner check, and not the body, that refused the stranger.
    /// </summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("claim")]
    [InlineData("comment")]
    [InlineData("print-status")]
    [InlineData("print-image-reorder")]
    [InlineData("print-image-default")]
    [InlineData("load-slot")]
    [InlineData("unload-slot")]
    [InlineData("printer-image-reorder")]
    [InlineData("spool-active")]
    [InlineData("spool-image-reorder")]
    [InlineData("project-image-reorder")]
    [InlineData("add-maintenance")]
    [InlineData("edit-maintenance")]
    public async Task ValidWrite_ByAStranger_IsRefused_AndByTheOwner_Succeeds(string write)
    {
        var (victim, attacker) = await SeedBothAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            // Only a running print can be completed or claimed, and only one that takes comments
            // can be commented on.
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints.Where(p => p.Id == victim.PrintId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, Print.PrintStatus.Printing).SetProperty(p => p.AllowComments, true), Ct);
        }

        var print = $"/api/Prints/{victim.PrintId}";
        var printer = $"/api/Printers/{victim.PrinterId}";
        var (method, url, body) = write switch
        {
            "complete" => (HttpMethod.Post, $"{print}/complete", (object?)new { status = (int)Print.PrintStatus.Success }),
            "claim" => (HttpMethod.Post, $"{print}/claim", new { externalSource = "isolation-test", externalId = Guid.NewGuid().ToString("N") }),
            "comment" => (HttpMethod.Post, $"{print}/comment", new { body = "taken" }),
            "print-status" => (HttpMethod.Put, $"{print}/status/Failed", null),
            "print-image-reorder" => (HttpMethod.Put, $"{print}/images/reorder", new { images = new[] { new { imageId = victim.PrintImageId, displayOrder = 3 } } }),
            "print-image-default" => (HttpMethod.Post, $"{print}/image/{victim.PrintImageId}/set-as-default", null),
            "load-slot" => (HttpMethod.Put, $"{printer}/slots/0", new { filamentId = victim.FilamentId }),
            "unload-slot" => (HttpMethod.Delete, $"{printer}/slots/0", null),
            "printer-image-reorder" => (HttpMethod.Put, $"{printer}/images/reorder", new[] { victim.PrinterImageId }),
            "spool-active" => (HttpMethod.Put, $"/api/Filaments/{victim.FilamentId}/active", new { isActive = false }),
            "spool-image-reorder" => (HttpMethod.Put, $"/api/Filaments/{victim.FilamentId}/images/reorder", new[] { victim.FilamentImageId }),
            "project-image-reorder" => (HttpMethod.Put, $"/api/Projects/{victim.ProjectId}/images/reorder", new[] { victim.ProjectImageId }),
            "add-maintenance" => (HttpMethod.Post, "/api/PrinterMaintenance", NewMaintenance(Guid.Empty)),
            "edit-maintenance" => (HttpMethod.Put, $"/api/PrinterMaintenance/{victim.MaintenanceId}", NewMaintenance(victim.MaintenanceId)),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        };
        object NewMaintenance(Guid id) =>
            new { id, printerId = victim.PrinterId, done = true, date = DateTimeOffset.UtcNow, category = "Taken", description = "taken" };

        await AssertRefusedAndUnchangedAsync(victim, attacker, method, url, body);

        var owner = await SendAsync(new Attacker(victim.OAuthUserId, victim.UserId, victim.PrinterId), method, url, body);
        Assert.True(owner.IsSuccessStatusCode, $"The owner's {method} {url} returned {(int)owner.StatusCode}: {await owner.Content.ReadAsStringAsync(Ct)}");
    }

    // ---- Visitor reads that must keep working ----

    [Fact]
    public async Task GetPrintById_PublicPrintOfAnotherUser_StillReturns200()
    {
        var (victim, attacker) = await SeedBothAsync();
        var response = await SendAsync(attacker, HttpMethod.Get, $"/api/Prints/{victim.PublicPrintId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Public benchy", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task GetPrintSummary_ForAnotherUsersPublicProfile_ListsOnlyPublicPrints()
    {
        var (victim, attacker) = await SeedBothAsync();
        var response = await SendAsync(attacker, HttpMethod.Get, $"/api/Prints/summary?userId={victim.PublicUserId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Public benchy", await response.Content.ReadAsStringAsync(Ct));

        var victimProfile = await SendAsync(attacker, HttpMethod.Get, $"/api/Prints/summary?userId={victim.UserId}");
        Assert.DoesNotContain(VictimIds.Marker, await victimProfile.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetProjectById_PublicProjectOfAnotherUser_StillReturns200()
    {
        var (victim, attacker) = await SeedBothAsync();
        var response = await SendAsync(attacker, HttpMethod.Get, $"/api/Projects/{victim.PublicProjectId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Public project", await response.Content.ReadAsStringAsync(Ct));
    }

    // ---- Sweep machinery ----

    private sealed record Attacker(string OAuthUserId, long UserId, long PrinterId);

    private async Task<(List<string> Leaks, List<string> Unmapped)> SweepAsync(VictimIds victim, Attacker attacker, bool readsOnly = false)
    {
        var leaks = new List<string>();
        var unmapped = new SortedSet<string>();
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

        foreach (var endpoint in endpoints)
        {
            var template = endpoint.RoutePattern.RawText?.TrimStart('/') ?? "";
            if (ExemptPrefixes.Any(p => template.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var controller = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerName ?? "(endpoint)";
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];

            var targetsVictim = false;
            var missing = false;
            var url = Parameter.Replace(template, match =>
            {
                var name = match.Groups["name"].Value;
                var (value, isVictimResource) = ValueFor(controller, template, name, victim);
                if (value is null)
                {
                    unmapped.Add($"{controller}.{name} ({template})");
                    missing = true;
                    return "x";
                }
                targetsVictim |= isVictimResource;
                return Uri.EscapeDataString(value);
            });
            if (missing)
            {
                continue;
            }

            foreach (var method in methods)
            {
                // Writes without a victim id in the route act on the caller's own data (and some
                // would deactivate the caller or call Stripe); only reads are swept there.
                if (method != "GET" && (readsOnly || !targetsVictim))
                {
                    continue;
                }

                var body = await CallAsync(attacker, new HttpMethod(method), "/" + url);
                if (body.Contains(VictimIds.Marker, StringComparison.OrdinalIgnoreCase))
                {
                    leaks.Add($"{method} /{url} ({controller})");
                }
            }
        }

        return (leaks, unmapped.ToList());
    }

    private async Task<string> CallAsync(Attacker attacker, HttpMethod method, string url)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, attacker.OAuthUserId);
        if (method != HttpMethod.Get && method != HttpMethod.Delete)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }
        try
        {
            using var response = await _client.SendAsync(request, timeout.Token);
            // Read to the end: a half-read streaming response would hold the shared SQLite
            // connection into the next request (docs/agents/testing.md).
            return await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            return $"(timed out: {method} {url})";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // TestServer rethrows an unhandled exception (a 500 in production). Not a leak by
            // itself; its message is still checked for the marker.
            return ex.Message;
        }
    }

    /// <summary>
    /// The value to put in a route parameter, and whether it names one of the victim's resources.
    /// Null means "no mapping yet": the sweep reports it.
    /// </summary>
    private static (string? Value, bool IsVictimResource) ValueFor(string controller, string template, string parameter, VictimIds v)
    {
        string? Victim(object id) => id.ToString();
        // Ids the victim has no row for (bridges, grants, comments, catalog entries): a value that
        // matches the route constraint, so the action runs, but names nothing of the victim's.
        // Those resources have their own foreign-id tests (BridgeManagementTests and others).
        const string Nothing = "999999";
        switch (parameter.ToLowerInvariant())
        {
            case "projectid":
                return (Victim(v.ProjectId), true);
            case "id":
                return controller switch
                {
                    "Seo" when template.StartsWith("api/Prints", StringComparison.OrdinalIgnoreCase) => (Victim(v.PrintId), true),
                    "Seo" when template.StartsWith("api/Projects", StringComparison.OrdinalIgnoreCase) => (Victim(v.ProjectId), true),
                    "Seo" when template.StartsWith("api/Users", StringComparison.OrdinalIgnoreCase) => (Victim(v.UserId), true),
                    "Users" or "Achievements" => (Victim(v.UserId), true),
                    // Spoolman's ids are spool numbers; its scheme answers 401 to this caller.
                    "Spoolman" or "SpoolmanWebUi" => (Victim(v.SpoolNumber), true),
                    "Bridges" or "DeviceGrants" or "Comments" => (Nothing, false),
                    "PrinterModels" => ("x", false),
                    "Printers" => (Victim(v.PrinterId), true),
                    "Prints" => (Victim(v.PrintId), true),
                    "Filaments" => (Victim(v.FilamentId), true),
                    "Projects" => (Victim(v.ProjectId), true),
                    "PrinterMaintenance" => (Victim(v.MaintenanceId), true),
                    "Connections" => (Victim(v.ConnectionId), true),
                    "Webhooks" => (Victim(v.WebhookId), true),
                    "UserApiKeys" => (Victim(v.ApiKeyId), true),
                    "SpoolmanConnections" => (Victim(v.SpoolmanConnectionId), true),
                    "Notifications" => (Victim(v.NotificationId), true),
                    _ => (null, false),
                };
            case "printid":
                return (Victim(v.PrintId), true);
            case "printerid":
                return (Victim(v.PrinterId), true);
            case "imageid":
                return controller switch
                {
                    "Printers" => (Victim(v.PrinterImageId), true),
                    "Filaments" => (Victim(v.FilamentImageId), true),
                    "Projects" => (Victim(v.ProjectImageId), true),
                    "Prints" => (Victim(v.PrintImageId), true),
                    _ => (null, false),
                };
            case "entryid":
                return controller == "Bridges" ? (Nothing, false) : (Victim(v.MaintenanceId), true);
            case "discoveredid" or "commentid":
                return (Nothing, false);
            case "fileid":
                return (Victim(v.AttachmentId), true);
            case "newstatus":
                return ("Success", false);
            case "uid":
                return ("04A1B2C3D4E5F6", false);
            case "field" or "grantid" or "token" or "entity" or "key" or "path" or "apikey" or "slug":
                return ("x", false);
            case "userid":
                return (Victim(v.UserId), true);
            case "spoolnumber":
                return (Victim(v.SpoolNumber), true);
            case "instanceid":
                return (v.ConnectionInstanceId, true);
            case "slot":
                return ("0", false);
            case "year":
                return ("2026", false);
            default:
                return (null, false);
        }
    }

    // ---- Seeding and assertions ----

    private async Task<(VictimIds Victim, Attacker Attacker)> SeedBothAsync() =>
        (await SeedVictimAsync(), await SeedAttackerAsync());

    private async Task<VictimIds> SeedVictimAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        return await VictimFixture.SeedAsync(db, Ct);
    }

    private async Task<Attacker> SeedAttackerAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User
        {
            OAuthUserId = $"auth0|attacker-{Guid.NewGuid():N}",
            DisplayName = "Attacker",
            ViewStatus = User.ProfileViewStatus.Public,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        var printer = new Printer { Name = "Attacker printer", UserId = user.Id, IsActive = true };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return new Attacker(user.OAuthUserId, user.Id, printer.Id);
    }

    private static AddPrintDTO NewPrint(long printerId) => new()
    {
        PrinterId = printerId,
        Title = "taken",
        Status = Print.PrintStatus.Success,
        ViewStatus = Print.PrintViewStatus.Private,
        StartDate = DateTimeOffset.UtcNow,
    };

    private async Task AssertRefusedAndUnchangedAsync(VictimIds victim, Attacker attacker, HttpMethod method, string url, object? body = null)
    {
        var before = await SnapshotAsync(victim);
        var response = await SendAsync(attacker, method, url, body);
        Assert.False(response.IsSuccessStatusCode, $"{method} {url} returned {(int)response.StatusCode}");
        Assert.DoesNotContain(VictimIds.Marker, await response.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await SnapshotAsync(victim));
    }

    private async Task AssertSpoolNotLoadedOnAsync(long printerId, Guid filamentId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        Assert.False(await db.PrinterFilament.AnyAsync(pf => pf.PrinterId == printerId && pf.FilamentId == filamentId, Ct));
    }

    private async Task<HttpResponseMessage> SendAsync(Attacker attacker, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, attacker.OAuthUserId);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }
        return await _client.SendAsync(request, Ct);
    }

    /// <summary>Everything about the victim's rows a stranger could change, as one comparable string.</summary>
    private async Task<string> SnapshotAsync(VictimIds v)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var s = new StringBuilder();

        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == v.UserId, Ct);
        s.AppendLine($"user {user.DisplayName} {user.ViewStatus} {user.DeactivationDateTime}");

        foreach (var p in await db.Printers.AsNoTracking().Where(p => p.UserId == v.UserId).OrderBy(p => p.Id).ToListAsync(Ct))
        {
            s.AppendLine($"printer {p.Id} {p.Name} {p.IsActive} {p.Description}");
        }
        foreach (var p in await db.Prints.AsNoTracking().Where(p => p.CreatedById == v.UserId).OrderBy(p => p.Id).ToListAsync(Ct))
        {
            s.AppendLine($"print {p.Id} {p.Title} {p.Status} {p.ViewStatus} {p.Notes} {p.ProjectId} {p.PrinterId} {p.UpdatedDate.Ticks}");
        }
        foreach (var f in await db.Filaments.AsNoTracking().Where(f => f.CreatedById == v.UserId).OrderBy(f => f.Id).ToListAsync(Ct))
        {
            s.AppendLine($"filament {f.Id} {f.DisplayName} {f.IsActive} {f.SpoolNumber} {f.UpdatedDate.Ticks}");
        }
        s.AppendLine($"adjustments {await db.FilamentAdjustments.CountAsync(a => a.FilamentId == v.FilamentId, Ct)}");
        s.AppendLine($"usage {await db.PrintFilament.CountAsync(pf => pf.FilamentId == v.FilamentId, Ct)}");
        s.AppendLine($"loaded {await db.PrinterFilament.IgnoreQueryFilters().CountAsync(pf => pf.PrinterId == v.PrinterId || pf.FilamentId == v.FilamentId, Ct)}");
        foreach (var p in await db.Projects.AsNoTracking().Where(p => p.CreatedById == v.UserId).OrderBy(p => p.Id).ToListAsync(Ct))
        {
            s.AppendLine($"project {p.Id} {p.Name} {p.Status} {p.ViewStatus} {p.Description} {p.UpdatedDate.Ticks}");
        }
        foreach (var m in await db.PrinterMaintenance.AsNoTracking().Where(m => m.PrinterId == v.PrinterId).OrderBy(m => m.Id).ToListAsync(Ct))
        {
            s.AppendLine($"maintenance {m.Id} {m.Done} {m.Description} {m.UpdatedDate.Ticks}");
        }
        s.AppendLine($"images {await db.PrintImages.CountAsync(i => i.PrintId == v.PrintId, Ct)} "
            + $"{await db.PrinterImages.CountAsync(i => i.PrinterId == v.PrinterId, Ct)} "
            + $"{await db.FilamentImages.CountAsync(i => i.FilamentId == v.FilamentId, Ct)} "
            + $"{await db.ProjectImages.CountAsync(i => i.ProjectId == v.ProjectId, Ct)}");
        s.AppendLine($"defaults {await db.PrintImages.CountAsync(i => i.PrintId == v.PrintId && i.IsDefault, Ct)} "
            + $"attachments {await db.PrintAttachments.CountAsync(a => a.PrintId == v.PrintId, Ct)}");
        s.AppendLine($"comments {await db.PrintComments.CountAsync(c => c.PrintId == v.PrintId, Ct)}");
        var connection = await db.Connections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == v.ConnectionId, Ct);
        s.AppendLine($"connection {connection?.DisplayName} {connection?.PrinterId}");
        var webhook = await db.WebhookSubscriptions.AsNoTracking().SingleOrDefaultAsync(w => w.Id == v.WebhookId, Ct);
        s.AppendLine($"webhook {webhook?.Enabled} {webhook?.Description} {webhook?.Url}");
        var key = await db.UserApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == v.ApiKeyId, Ct);
        s.AppendLine($"apikey {key?.IsDeleted} {key?.Description}");
        var spoolman = await db.SpoolmanConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == v.SpoolmanConnectionId, Ct);
        s.AppendLine($"spoolman {spoolman?.Name} {spoolman?.RevokedAt} {spoolman?.DisabledAt}");
        var notification = await db.Notifications.AsNoTracking().SingleOrDefaultAsync(n => n.Id == v.NotificationId, Ct);
        s.AppendLine($"notification {notification?.IsRead} {notification?.Title}");
        return s.ToString();
    }
}
