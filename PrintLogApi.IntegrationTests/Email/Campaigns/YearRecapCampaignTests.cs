using Microsoft.EntityFrameworkCore;
using PrintLogApi.Email;
using PrintLogApi.Email.Campaigns;
using PrintLogApi.Email.Templates;
using PrintLogApi.Email.Tokens;
using PrintLogApi.IntegrationTests.Email.Golden;
using PrintLogApi.IntegrationTests.YearRecaps;
using PrintLogApi.Models;
using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.Email.Campaigns;

public class YearRecapCampaignTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public YearRecapCampaignTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmailOptions Options(DateOnly? sendDate = null)
    {
        var options = new EmailOptions
        {
            WebBaseUrl = "https://www.3dprintlog.test",
            ApiBaseUrl = "https://api.3dprintlog.test",
            PostalAddress = "PO Box 0, Testville, USA",
        };
        if (sendDate is not null)
        {
            options.Campaigns[EmailOptions.CampaignKey(YearRecapCampaign.CampaignName)] = new CampaignOptions { Enabled = true, SendDate = sendDate };
        }
        return options;
    }

    private static YearRecapCampaign Campaign(IServiceScope scope, DateOnly? sendDate = null)
    {
        var wrapped = Microsoft.Extensions.Options.Options.Create(Options(sendDate));
        var sp = scope.ServiceProvider;
        var links = new EmailLinkBuilder(wrapped);
        return new YearRecapCampaign(
            sp.GetRequiredService<PrintLogContext>(),
            sp.GetRequiredService<IEmailTemplateRenderer>(),
            new EmailFooterFactory(links, sp.GetRequiredService<IEmailTokenService>(), wrapped),
            links,
            new EmailAssets(wrapped),
            wrapped,
            Microsoft.Extensions.Options.Options.Create(new YearRecapOptions { Year = 2026 }));
    }

    /// <summary>A user with one print in 2026 and a recap row holding <paramref name="stats"/>.</summary>
    private async Task<User> SeedAsync(YearRecapStats? stats = null, string? zone = null, string persona = PersonaRules.RainbowMaker, bool recap = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await EmailTestData.CreateUserAsync(db);
        user.DisplayName = "Ada Lovelace";
        await db.SaveChangesAsync(Ct);
        if (zone is not null)
        {
            await CampaignTestData.SetZoneAsync(db, user.Id, zone);
        }
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        if (recap)
        {
            db.YearRecaps.Add(new YearRecap
            {
                UserId = user.Id,
                Year = 2026,
                StatsJson = YearRecapJson.Write(stats ?? Standard()),
                PersonaKey = persona,
                ComputedAt = DateTimeOffset.UtcNow,
                Version = 1,
            });
            await db.SaveChangesAsync(Ct);
        }
        return user;
    }

    internal static YearRecapStats Standard() => PersonaRulesTests.Plain(142, 610.4) with
    {
        FilamentGrams = 12_400,
        FilamentMeters = 4_150,
        Palette = YearRecapImageTests.Palette,
        LastPrintAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
    };

    internal static YearRecapStats Light() => PersonaRulesTests.Plain(3, 7.2) with
    {
        FilamentGrams = 150,
        FilamentMeters = 50,
        Palette = [new PaletteEntry("#E53935", "Red", 150)],
        IsQuiet = true,
        LastPrintAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero),
    };

    internal static YearRecapStats Quiet() => Standard() with
    {
        IsQuiet = true,
        LastPrintAt = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero),
    };

    private async Task<List<DueEmail>> DueForAsync(long userId, DateTimeOffset now, DateOnly? sendDate = null)
    {
        using var scope = _factory.Services.CreateScope();
        return (await Campaign(scope, sendDate).FindDueAsync(now, Ct)).Where(d => d.UserId == userId).ToList();
    }

    private async Task<RenderedEmail?> RenderAsync(long userId, string key = "2026")
    {
        using var scope = _factory.Services.CreateScope();
        return await Campaign(scope).RenderAsync(EmailTestData.OutboxRow(userId, YearRecapCampaign.CampaignName, key), Ct);
    }

    private async Task SetCommunityAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        await db.YearRecapCommunities.Where(c => c.Year == 2026).ExecuteDeleteAsync(Ct);
        db.YearRecapCommunities.Add(new YearRecapCommunity
        {
            Year = 2026,
            StatsJson = YearRecapJson.Write(Community()),
            EligibleUsers = 1234,
            ComputedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
    }

    internal static YearRecapCommunityStats Community() => new(
        48_210, 190_455.5, 3_120.4, 1_040_000, 1234, 2_100, "PLA",
        new Dictionary<string, int> { [PersonaRules.Maker] = 1234 },
        new Breakpoints(1, 2, 3, 4, 5), new Breakpoints(1, 2, 3, 4, 5));

    [Fact]
    public void Contract()
    {
        using var scope = _factory.Services.CreateScope();
        var campaign = Campaign(scope);
        Assert.Equal("year-recap", campaign.Name);
        Assert.Equal(EmailSettingTypes.MonthlyRecap, campaign.PreferenceSettingTypeId);
        Assert.True(campaign.CountsTowardFrequencyCap);
        Assert.False(campaign.ExemptFromFrequencyCap);
        Assert.Equal(TimeSpan.FromDays(5), campaign.Lifetime);
        Assert.Equal(new DateOnly(2026, 12, 15), campaign.SendDate);
        Assert.Contains(scope.ServiceProvider.GetServices<IEmailCampaign>(), c => c is YearRecapCampaign);
    }

    // ---------- due ----------

    [Fact]
    public async Task Due_AtSendDateLocalSendHour_PerZone()
    {
        var auckland = await SeedAsync(zone: "Pacific/Auckland");
        var chicago = await SeedAsync();
        var nzNine = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero); // Dec 15 09:00 NZDT
        var chicagoNine = new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero); // Dec 15 09:00 CST

        Assert.Equal([new DueEmail(auckland.Id, "2026", nzNine)], await DueForAsync(auckland.Id, nzNine));
        Assert.Empty(await DueForAsync(chicago.Id, nzNine));
        Assert.Equal([new DueEmail(chicago.Id, "2026", chicagoNine)], await DueForAsync(chicago.Id, chicagoNine));
    }

    [Fact]
    public async Task NotDue_BeforeTheSendDate_OrAfterItsLifetime()
    {
        var user = await SeedAsync();
        Assert.Empty(await DueForAsync(user.Id, new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero)));
        Assert.Empty(await DueForAsync(user.Id, new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task SendDate_IsConfigurable()
    {
        var user = await SeedAsync();
        var dec15 = new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        var dec16 = new DateTimeOffset(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

        Assert.Empty(await DueForAsync(user.Id, dec15, new DateOnly(2026, 12, 16)));
        Assert.Equal([new DueEmail(user.Id, "2026", dec16)], await DueForAsync(user.Id, dec16, new DateOnly(2026, 12, 16)));
    }

    [Fact]
    public async Task NotDue_WithoutRecapRow()
    {
        var user = await SeedAsync(recap: false);
        Assert.Empty(await DueForAsync(user.Id, new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero)));
    }

    // Review Focus 4: a user pending deletion is not queued.
    [Fact]
    public async Task NotDue_ForDeletedUser()
    {
        var user = await SeedAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.DeactivationDateTime, DateTimeOffset.UtcNow), Ct);
        }

        Assert.Empty(await DueForAsync(user.Id, new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task NotDue_WhenAlreadyQueued()
    {
        var user = await SeedAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            db.EmailOutbox.Add(EmailTestData.OutboxRow(user.Id, YearRecapCampaign.CampaignName, "2026"));
            await db.SaveChangesAsync(Ct);
        }

        Assert.Empty(await DueForAsync(user.Id, new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero)));
    }

    // ---------- render ----------

    [Fact]
    public async Task Render_Subject_Standard()
    {
        var user = await SeedAsync();

        var email = await RenderAsync(user.Id);

        Assert.NotNull(email);
        Assert.Equal("Your 2026 in prints: 142 prints, 610 hours", email.Subject);
        Assert.Contains("https://www.3dprintlog.test/year/2026?utm_source=email&utm_medium=email&utm_campaign=year-recap&utm_content=2026", email.Text);
        Assert.Contains("https://www.3dprintlog.test/assets/email/v1/personas/rainbow-maker.png", email.Html);
        Assert.Contains("Rainbow Maker", email.Text);
        Assert.Contains("bgcolor=\"#E53935\"", email.Html);
        Assert.DoesNotContain("quiet since", email.Text);
        Assert.Equal(EmailSettingTypes.MonthlyRecap, email.UnsubscribeCategory);
    }

    [Fact]
    public async Task Variant_Light_ForUnderFivePrints()
    {
        await SetCommunityAsync();
        var user = await SeedAsync(Light(), persona: PersonaRules.Maker);

        var email = await RenderAsync(user.Id);

        Assert.Equal("Your 2026 in prints, and what 3D Print Log users made together", email!.Subject);
        Assert.Contains("So far in 2026 you've logged 3 prints and 7h of printing.", email.Text);
        Assert.Contains("Together, 1,234 makers logged 48,210 prints and 190,456 hours of printing, using 3,120 kg of filament.", email.Text);
        Assert.Equal("light", (string?)email.Exposure["variant"]);
    }

    [Fact]
    public async Task Variant_Quiet_ShowsQuietSinceMonth()
    {
        var user = await SeedAsync(Quiet());

        var email = await RenderAsync(user.Id);

        Assert.Equal("Your 2026 in prints: 142 prints, 610 hours", email!.Subject);
        Assert.Contains("Your printers have been quiet since September.", email.Text);
        Assert.Contains("https://www.3dprintlog.test/docs/printlog-bridge?utm_source=email&utm_medium=email&utm_campaign=year-recap&utm_content=2026", email.Text);
        Assert.Equal("quiet", (string?)email.Exposure["variant"]);
    }

    [Fact]
    public async Task Quiet_TakesPrecedenceOverStandard_LightTakesPrecedenceOverQuiet()
    {
        var standard = await SeedAsync();
        var quiet = await SeedAsync(Quiet());
        var lightAndQuiet = await SeedAsync(Light());

        Assert.Equal("standard", (string?)(await RenderAsync(standard.Id))!.Exposure["variant"]);
        Assert.Equal("quiet", (string?)(await RenderAsync(quiet.Id))!.Exposure["variant"]);
        var light = (await RenderAsync(lightAndQuiet.Id))!;
        Assert.Equal("light", (string?)light.Exposure["variant"]);
        Assert.DoesNotContain("quiet since", light.Text);
    }

    // Review Focus 2.
    [Fact]
    public async Task Render_NoPalette_NoBadges_NoCommunity_DoesNotThrow()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().YearRecapCommunities.Where(c => c.Year == 2026).ExecuteDeleteAsync(Ct);
        }
        var bare = PersonaRulesTests.Plain(1, 0) with { FilamentGrams = 0, FilamentMeters = 0, TopMaterial = null };
        var user = await SeedAsync(bare, persona: PersonaRules.Maker);

        var email = await RenderAsync(user.Id);

        Assert.NotNull(email);
        Assert.DoesNotContain("Your colors", email.Html);
        Assert.DoesNotContain("Together,", email.Text);
    }

    [Fact]
    public async Task Render_ReturnsNull_WhenRecapNoLongerHasPrints()
    {
        var user = await SeedAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints.Where(p => p.CreatedById == user.Id).ExecuteDeleteAsync(Ct);
        }

        Assert.Null(await RenderAsync(user.Id));
    }

    [Fact]
    public async Task Render_ReturnsNull_WithoutRecapRow_OrBadKey()
    {
        var user = await SeedAsync(recap: false);
        Assert.Null(await RenderAsync(user.Id));
        Assert.Null(await RenderAsync(user.Id, "not-a-year"));
    }

    [Fact]
    public async Task Exposure_HasYearVariantPersonaPrintCount()
    {
        var user = await SeedAsync();

        var exposure = (await RenderAsync(user.Id))!.Exposure;

        Assert.Equal(2026, (int?)exposure["year"]);
        Assert.Equal("standard", (string?)exposure["variant"]);
        Assert.Equal(PersonaRules.RainbowMaker, (string?)exposure["persona"]);
        Assert.Equal(142, (int?)exposure["printCount"]);
    }

    // ---------- test sends (review item 3) ----------

    private static EmailOptions TestSendOptions(long[] allowList, YearRecapVariant? variant, bool enabled = true)
    {
        var options = Options(new DateOnly(2026, 12, 15));
        options.AllowListUserIds = allowList;
        options.Campaigns[EmailOptions.CampaignKey(YearRecapCampaign.CampaignName)].TestSend = new YearRecapTestSendOptions { Enabled = enabled, Variant = variant };
        return options;
    }

    private static YearRecapTestCampaign TestCampaign(IServiceScope scope, EmailOptions settings)
    {
        var wrapped = Microsoft.Extensions.Options.Options.Create(settings);
        var sp = scope.ServiceProvider;
        var links = new EmailLinkBuilder(wrapped);
        var recapOptions = Microsoft.Extensions.Options.Options.Create(new YearRecapOptions { Year = 2026 });
        var recap = new YearRecapCampaign(
            sp.GetRequiredService<PrintLogContext>(),
            sp.GetRequiredService<IEmailTemplateRenderer>(),
            new EmailFooterFactory(links, sp.GetRequiredService<IEmailTokenService>(), wrapped),
            links,
            new EmailAssets(wrapped),
            wrapped,
            recapOptions);
        return new YearRecapTestCampaign(sp.GetRequiredService<PrintLogContext>(), recap, wrapped, recapOptions);
    }

    private static readonly DateTimeOffset TestNow = new(2026, 12, 1, 15, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TestSend_QueuesOnlyAllowListedUsers_NowAndUnderATestKey()
    {
        var chris = await SeedAsync();
        var someoneElse = await SeedAsync();
        var settings = TestSendOptions([chris.Id], YearRecapVariant.Light);

        using var scope = _factory.Services.CreateScope();
        var due = await TestCampaign(scope, settings).FindDueAsync(TestNow, Ct);

        Assert.Equal([new DueEmail(chris.Id, "2026-test-light-202612011530", TestNow)], due.Where(d => d.UserId == chris.Id || d.UserId == someoneElse.Id));
        Assert.DoesNotContain(due, d => d.PeriodKey == "2026");

        // The real campaign is untouched: on Dec 1 it queues no one, test mode or not.
        var real = Campaign(scope, new DateOnly(2026, 12, 15));
        Assert.Empty(await real.FindDueAsync(TestNow, Ct));
    }

    [Fact]
    public async Task TestSend_WithAnEmptyAllowList_OrSwitchedOff_QueuesNothing()
    {
        var user = await SeedAsync();
        using var scope = _factory.Services.CreateScope();

        Assert.Empty(await TestCampaign(scope, TestSendOptions([], YearRecapVariant.Standard)).FindDueAsync(TestNow, Ct));
        var off = TestSendOptions([user.Id], YearRecapVariant.Standard, enabled: false);
        Assert.Empty(await TestCampaign(scope, off).FindDueAsync(TestNow, Ct));
        Assert.False(TestCampaign(scope, off).IsEnabledIn(off, enabledByDefault: false));
        Assert.True(TestCampaign(scope, TestSendOptions([user.Id], null)).IsEnabledIn(TestSendOptions([user.Id], null), enabledByDefault: false));
    }

    [Fact]
    public async Task TestSend_IsNotRepeatedWithinTheHour_ThenRepeatable()
    {
        var user = await SeedAsync();
        var settings = TestSendOptions([user.Id], YearRecapVariant.Quiet);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            db.EmailOutbox.Add(EmailTestData.OutboxRow(user.Id, YearRecapTestCampaign.CampaignName, YearRecapTestCampaign.PeriodKey(2026, YearRecapVariant.Quiet, TestNow), TestNow));
            await db.SaveChangesAsync(Ct);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var campaign = TestCampaign(scope, settings);
            Assert.DoesNotContain(await campaign.FindDueAsync(TestNow.AddMinutes(59), Ct), d => d.UserId == user.Id);
            Assert.Contains(await campaign.FindDueAsync(TestNow.AddMinutes(61), Ct), d => d.UserId == user.Id && d.PeriodKey == "2026-test-quiet-202612011631");

            // Another variant is its own test.
            var light = TestCampaign(scope, TestSendOptions([user.Id], YearRecapVariant.Light));
            Assert.Contains(await light.FindDueAsync(TestNow.AddMinutes(5), Ct), d => d.UserId == user.Id);
        }
    }

    [Theory]
    [InlineData("2026-test-quiet-202612011530", "quiet")]
    [InlineData("2026-test-light-202612011530", "light")]
    [InlineData("2026-test-natural-202612011530", "standard")]
    public async Task TestSend_RendersTheRequestedVariant(string key, string variant)
    {
        await SetCommunityAsync();
        var user = await SeedAsync();

        using var scope = _factory.Services.CreateScope();
        var email = await TestCampaign(scope, TestSendOptions([user.Id], null)).RenderAsync(EmailTestData.OutboxRow(user.Id, YearRecapTestCampaign.CampaignName, key), Ct);

        Assert.NotNull(email);
        Assert.Equal(variant, (string?)email.Exposure["variant"]);
        Assert.Contains($"utm_content={key}", email.Text);
    }

    [Theory]
    [InlineData("2026")]
    [InlineData("2026-test-bogus-202612011530")]
    [InlineData("nonsense")]
    public async Task TestSend_RendersNothingForAnotherKey(string key)
    {
        var user = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        Assert.Null(await TestCampaign(scope, TestSendOptions([user.Id], null)).RenderAsync(EmailTestData.OutboxRow(user.Id, YearRecapTestCampaign.CampaignName, key), Ct));
    }

    [Fact]
    public void TestSend_NeitherCountsTowardNorWaitsForTheCap_AndSkipsTheHoldout()
    {
        using var scope = _factory.Services.CreateScope();
        IEmailCampaign campaign = TestCampaign(scope, TestSendOptions([1], null));
        Assert.Equal("year-recap-test", campaign.Name);
        Assert.False(campaign.CountsTowardFrequencyCap);
        Assert.True(campaign.ExemptFromFrequencyCap);
        Assert.False(campaign.UsesHoldout);
        Assert.Contains(scope.ServiceProvider.GetServices<IEmailCampaign>(), c => c is YearRecapTestCampaign);
    }

    // ---------- golden ----------

    internal static YearRecapEmailModel GoldenModel(YearRecapVariant variant = YearRecapVariant.Standard)
    {
        var assets = new EmailAssets(Microsoft.Extensions.Options.Options.Create(new EmailOptions { WebBaseUrl = "https://www.3dprintlog.test" }));
        const string link = "https://www.3dprintlog.test/year/2026?utm_source=email&utm_medium=email&utm_campaign=year-recap&utm_content=2026";
        return variant switch
        {
            YearRecapVariant.Light => new YearRecapEmailModel(
                "Ada Lovelace", 2026, variant, "The Maker", assets.Persona(PersonaRules.Maker),
                3, 7.2, 150, 50, [new PaletteEntry("#E53935", "Red", 150)], null,
                new YearRecapCommunityLine(1234, 48_210, 190_455.5, 3_120.4), link, null),
            _ => new YearRecapEmailModel(
                "Ada Lovelace", 2026, variant, "Rainbow Maker", assets.Persona(PersonaRules.RainbowMaker),
                142, 610.4, 12_400, 4_150, YearRecapImageTests.Palette,
                variant == YearRecapVariant.Quiet ? "September" : null, null, link,
                variant == YearRecapVariant.Quiet
                    ? "https://www.3dprintlog.test/docs/printlog-bridge?utm_source=email&utm_medium=email&utm_campaign=year-recap&utm_content=2026"
                    : null),
        };
    }

    [Theory]
    [InlineData(YearRecapVariant.Standard, "year-recap")]
    [InlineData(YearRecapVariant.Light, "year-recap-light")]
    [InlineData(YearRecapVariant.Quiet, "year-recap-quiet")]
    public async Task Golden(YearRecapVariant variant, string name)
    {
        var renderer = _factory.Services.GetRequiredService<IEmailTemplateRenderer>();
        var (html, text) = await YearRecapTemplates.RenderAsync(renderer, GoldenModel(variant), CampaignTestData.Footer);

        GoldenFile.AssertMatches(html, $"{name}.approved.html");
        GoldenFile.AssertMatches(text, $"{name}.approved.txt");
    }

    [Fact]
    public void PaletteWidths_SumTo100_AndKeepThinColorsVisible()
    {
        var widths = YearRecapTemplates.PaletteWidths([new("#000000", null, 1000), new("#FFFFFF", null, 1)]);
        Assert.Equal(100, widths.Sum(w => w.Percent));
        Assert.Equal(4, widths[1].Percent);
        Assert.Empty(YearRecapTemplates.PaletteWidths([]));
    }
}
