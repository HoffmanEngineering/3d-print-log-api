using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Seo;
using PrintLogApi.Models.DTOs.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class PublicYearRecapTests : IClassFixture<YearRecapClockFactory>
{
    private readonly YearRecapClockFactory _factory;

    public PublicYearRecapTests(YearRecapClockFactory factory)
    {
        _factory = factory;
        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int month, int day) => new(2026, month, day, 12, 0, 0, TimeSpan.Zero);

    internal sealed record Seeded(User User, Print Featured, string Slug);

    /// <summary>A user with a costed, titled print, a recap made public, and a featured print with a photo.</summary>
    private async Task<Seeded> PublicRecapAsync(Print.PrintViewStatus featuredView = Print.PrintViewStatus.Public, string displayName = "Ada Lovelace")
    {
        User user;
        Print featured;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            user = await EmailTestData.CreateUserAsync(db);
            user.DisplayName = displayName;
            await db.SaveChangesAsync(Ct);
            var printer = await CampaignTestData.PrinterAsync(db, user.Id, "Secret Printer Name");
            featured = await CampaignTestData.PrintAsync(db, user.Id, printer.Id, At(3, 1), printSeconds: 7200);
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, At(4, 1));
            await db.Prints.Where(p => p.Id == featured.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ViewStatus, featuredView)
                .SetProperty(p => p.Title, "Private Title Benchy")
                .SetProperty(p => p.Notes, "secret notes"), Ct);
            var file = new Models.File { Id = Guid.NewGuid(), Path = $"prints/{Guid.NewGuid():N}.jpg", CreatedById = user.Id, UpdatedById = user.Id };
            db.Files.Add(file);
            db.PrintImages.Add(new PrintImage { PrintId = featured.Id, FileId = file.Id, IsDefault = true, ContentType = "image/jpeg", CreatedById = user.Id, UpdatedById = user.Id });
            await db.SaveChangesAsync(Ct);
        }

        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/YearRecaps/2026/visibility") { Content = JsonContent.Create(new { isPublic = true }) };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        var url = (await (await client.SendAsync(request, Ct)).Content.ReadFromJsonAsync<RecapVisibilityDto>(Ct))!.PublicUrl!;
        return new Seeded(user, featured, url[(url.LastIndexOf('/') + 1)..]);
    }

    private async Task SetPublicAsync(User user, bool isPublic)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/YearRecaps/2026/visibility") { Content = JsonContent.Create(new { isPublic }) };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        (await _factory.CreateClient().SendAsync(request, Ct)).EnsureSuccessStatusCode();
    }

    /// <summary>Status, headers (less Date) and body (less the per-request trace id), for comparing two responses.</summary>
    private static async Task<string> FingerprintAsync(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(h => h.Key != "Date")
            .OrderBy(h => h.Key, StringComparer.Ordinal)
            .Select(h => $"{h.Key}: {string.Join(",", h.Value)}");
        var body = Regex.Replace(await response.Content.ReadAsStringAsync(Ct), "\"traceId\":\"[^\"]*\"", "\"traceId\":\"\"");
        return $"{(int)response.StatusCode}\n{string.Join("\n", headers)}\n{body}";
    }

    [Theory]
    [InlineData("")]
    [InlineData("/seo")]
    public async Task MissingAndPrivate_GiveIdenticalResponses(string suffix)
    {
        var hidden = await PublicRecapAsync();
        await SetPublicAsync(hidden.User, false);
        var client = _factory.CreateClient();

        var missing = await client.GetAsync($"/api/YearRecaps/public/zzzzzzzzzz{suffix}", Ct);
        var priv = await client.GetAsync($"/api/YearRecaps/public/{hidden.Slug}{suffix}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, priv.StatusCode);
        Assert.Equal(await FingerprintAsync(missing), await FingerprintAsync(priv));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/seo")]
    [InlineData("/social-image")]
    public async Task OwnerPendingDeletion_Is404(string suffix)
    {
        var seeded = await PublicRecapAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Users.Where(u => u.Id == seeded.User.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.DeactivationDateTime, DateTimeOffset.UtcNow), Ct);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}{suffix}", Ct)).StatusCode);
    }

    [Fact]
    public async Task WithdrawnRecap_Is404()
    {
        var seeded = await PublicRecapAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecaps.Where(r => r.UserId == seeded.User.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsWithdrawn, true), Ct);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Disabled_PublicEndpointsAre404()
    {
        var seeded = await PublicRecapAsync();
        using var disabled = _factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration(c =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["YearRecap:Enabled"] = "false" })));

        foreach (var suffix in new[] { "", "/seo", "/social-image" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await disabled.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}{suffix}", Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task Public_ShowsTheRecap_AndNeverContainsCostOrPrivateData()
    {
        var seeded = await PublicRecapAsync();

        var response = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=300", response.Headers.CacheControl!.ToString());
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotMatch("(?i)cost", body);
        Assert.DoesNotContain("Secret Printer Name", body);
        Assert.DoesNotContain("secret notes", body);
        Assert.DoesNotContain(seeded.User.Email!, body);
        var dto = (await response.Content.ReadFromJsonAsync<PublicYearRecapDto>(Ct))!;
        Assert.Equal("Ada Lovelace", dto.DisplayName);
        Assert.Equal(2, dto.PrintCount);
        Assert.Equal(seeded.Featured.Id, dto.FeaturedPrint!.Id);
        Assert.Equal("Private Title Benchy", dto.FeaturedPrint.Title); // public, so its title may show
    }

    // Review Focus 3: a featured print that is not Public is dropped from the public page.
    [Theory]
    [InlineData(Print.PrintViewStatus.Private)]
    [InlineData(Print.PrintViewStatus.Unlisted)]
    public async Task FeaturedPrint_NotPublic_IsOmitted(Print.PrintViewStatus view)
    {
        var seeded = await PublicRecapAsync(view);

        var response = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}", Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("Private Title Benchy", body);
        Assert.Null((await response.Content.ReadFromJsonAsync<PublicYearRecapDto>(Ct))!.FeaturedPrint);
    }

    [Fact]
    public async Task Seo_CacheHeader_Public300_AndShape()
    {
        var seeded = await PublicRecapAsync();

        var response = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}/seo", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=300", response.Headers.CacheControl!.ToString());
        var seo = (await response.Content.ReadFromJsonAsync<SeoMetadataDto>(Ct))!;
        Assert.Equal("recap", seo.Type);
        Assert.Equal("Ada Lovelace's 2026 in prints | 3D Print Log", seo.Title);
        Assert.Equal($"https://www.3dprintlog.test/recap/2026/{seeded.Slug}", seo.CanonicalUrl);
        Assert.Matches($@"/api/YearRecaps/public/{seeded.Slug}/social-image\?v=\d+$", seo.Image!.Url);
        Assert.Equal(1200, seo.Image.Width);
        Assert.Equal(630, seo.Image.Height);
        Assert.DoesNotContain("Secret Printer Name", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task TurningPrivate_ThenPublic_RestoresTheSameSlug()
    {
        var seeded = await PublicRecapAsync();
        await SetPublicAsync(seeded.User, false);
        await SetPublicAsync(seeded.User, true);

        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{seeded.Slug}", Ct)).StatusCode);
    }
}
