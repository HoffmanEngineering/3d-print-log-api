using System.Net;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.Services;
using PrintLogApi.YearRecaps;
using SkiaSharp;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class YearRecapImageTests : IClassFixture<YearRecapClockFactory>
{
    private readonly YearRecapClockFactory _factory;

    public YearRecapImageTests(YearRecapClockFactory factory)
    {
        _factory = factory;
        _factory.Clock.SetUtcNow(YearRecapClockFactory.Pinned);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly IReadOnlyList<PaletteEntry> Palette =
    [
        new("#E53935", "Red", 900), new("#1E88E5", "Blue", 600), new("#FDD835", "Yellow", 300),
        new("#212121", "Black", 250), new("#FAFAFA", "White", 200), new("#43A047", "Green", 120),
    ];

    internal static RecapImageModel Model(byte[]? photo = null, string name = "Ada Lovelace", IReadOnlyList<PaletteEntry>? palette = null) =>
        new(name, 2026, PersonaRules.RainbowMaker, "Rainbow Maker", 142, 610.4, 2_740, palette ?? Palette, photo);

    /// <summary>A stand-in photo: a gradient with a shape, so cropping is visible.</summary>
    internal static byte[] Photo(int width = 1600, int height = 1200)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height), [SKColors.Orange, SKColors.Teal], SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { Shader = shader })
        {
            surface.Canvas.DrawRect(0, 0, width, height, paint);
        }
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            surface.Canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 4f, paint);
        }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static SKCodec Decode(byte[] bytes) => SKCodec.Create(new SKMemoryStream(bytes));

    [Fact]
    public void Story_Is1080x1920Png()
    {
        using var codec = Decode(YearRecapImageRenderer.Render(Model(Photo()), RecapImageKind.Story));
        Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
        Assert.Equal(1080, codec.Info.Width);
        Assert.Equal(1920, codec.Info.Height);
    }

    [Fact]
    public void Social_Is1200x630Jpeg()
    {
        using var codec = Decode(YearRecapImageRenderer.Render(Model(Photo()), RecapImageKind.Social));
        Assert.Equal(SKEncodedImageFormat.Jpeg, codec.EncodedFormat);
        Assert.Equal(1200, codec.Info.Width);
        Assert.Equal(630, codec.Info.Height);
    }

    // Review Focus 2: no palette, no photo, no hours, an empty name.
    [Theory]
    [InlineData(RecapImageKind.Story)]
    [InlineData(RecapImageKind.Social)]
    public void Renders_WithEveryOptionalFieldMissing(RecapImageKind kind)
    {
        var model = new RecapImageModel("", 2026, "unknown-persona", "", 0, 0, 0, [], null);
        Assert.NotEmpty(YearRecapImageRenderer.Render(model, kind));
    }

    // Without its art a persona falls back to the colored circle, which is a placeholder, not a design.
    [Fact]
    public void EveryPersona_HasBundledArt()
    {
        foreach (var key in PersonaRules.Keys)
        {
            using var stream = typeof(YearRecapImageRenderer).Assembly.GetManifestResourceStream($"PrintLogApi.Assets.YearRecap.personas.{key}.png");
            Assert.True(stream is not null, $"No art for persona '{key}'.");
            using var bitmap = SKBitmap.Decode(stream);
            Assert.True(bitmap is { Width: 512, Height: 512 }, $"Persona '{key}' art is not 512x512.");
        }
    }

    [Theory]
    [InlineData(RecapImageKind.Story)]
    [InlineData(RecapImageKind.Social)]
    public void Renders_LongAndNonLatinNames_AndAnUndecodablePhoto(RecapImageKind kind)
    {
        Assert.NotEmpty(YearRecapImageRenderer.Render(Model(name: new string('W', 120)), kind));
        Assert.NotEmpty(YearRecapImageRenderer.Render(Model(name: "山田 太郎 🖨️"), kind));
        Assert.NotEmpty(YearRecapImageRenderer.Render(Model(photo: [1, 2, 3]), kind));
    }

    // M4: whatever is drawn has a glyph in the font it is drawn with (no tofu boxes on Linux, where
    // there are no system fonts to fall back on).
    [Theory]
    [InlineData("Ada Lovelace", "Ada Lovelace")]
    [InlineData("Ада Лавлейс", "Ада Лавлейс")]
    [InlineData("Αδα Λάβλεϊς", "Αδα Λάβλεϊς")]
    [InlineData("Ada 🖨️ Lovelace", "Ada Lovelace")]
    [InlineData("👩‍🔧", null)]
    [InlineData("山田 太郎", null)]
    [InlineData("山田 太郎 🖨️", null)]
    public void Drawable_KeepsWhatTheBundledFontsCanDraw(string name, string? expected)
    {
        var drawable = YearRecapImageRenderer.Drawable(name);

        Assert.Equal(expected, drawable);
        if (drawable is not null)
        {
            Assert.True(YearRecapImageRenderer.TypefaceFor(drawable, bold: false).ContainsGlyphs(drawable));
            Assert.True(YearRecapImageRenderer.TypefaceFor(drawable, bold: true).ContainsGlyphs(drawable));
        }
    }

    [Fact]
    public void TheFallbackName_IsDrawable()
        => Assert.Equal(PublicYearRecapService.UnnamedMaker, YearRecapImageRenderer.Drawable(PublicYearRecapService.UnnamedMaker));

    [Theory]
    [InlineData(RecapImageKind.Story)]
    [InlineData(RecapImageKind.Social)]
    public void Renders_ALongNameOfAccentedAndCyrillicLetters(RecapImageKind kind)
        => Assert.NotEmpty(YearRecapImageRenderer.Render(Model(name: string.Concat(Enumerable.Repeat("Ё́ле́на ", 40))), kind));

    // M5: a large photo is decoded at about the size it is drawn, not at full resolution.
    [Fact]
    public void DecodePhoto_ScalesDownToTheTarget()
    {
        using var bitmap = YearRecapImageRenderer.DecodePhoto(Photo(4000, 3000), new SKSizeI(900, 520));

        Assert.NotNull(bitmap);
        Assert.True(bitmap.Width >= 900 && bitmap.Height >= 520, $"{bitmap.Width}x{bitmap.Height}");
        Assert.True(bitmap.Width <= 2000, $"{bitmap.Width}x{bitmap.Height}");
    }

    [Fact]
    public void DecodePhoto_ASmallPhotoIsNotUpscaled()
    {
        using var bitmap = YearRecapImageRenderer.DecodePhoto(Photo(300, 200), new SKSizeI(900, 520));
        Assert.Equal((300, 200), (bitmap!.Width, bitmap.Height));
    }

    [Fact]
    public void Stats_Format()
    {
        Assert.Equal([("142", "prints"), ("610", "hours"), ("2.7", "km of filament")], YearRecapImageRenderer.Stats(Model()));
        Assert.Equal([("1", "print"), ("1", "hour"), ("420", "m of filament")],
            YearRecapImageRenderer.Stats(Model() with { PrintCount = 1, PrintHours = 1.2, FilamentMeters = 420 }));
        Assert.Equal(("1", "hour"), YearRecapImageRenderer.Stats(Model() with { PrintHours = 0.5 })[1]);
    }

    // ---------- endpoints ----------

    private async Task<(User User, Print Featured, string PhotoPath)> SeedAsync(Print.PrintViewStatus featuredView)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        var featured = await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), printSeconds: 7200);
        await db.Prints.Where(p => p.Id == featured.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.ViewStatus, featuredView), Ct);

        var blobName = $"{Guid.NewGuid():N}.jpg";
        var blobs = (InMemoryBlobStorageService)scope.ServiceProvider.GetRequiredService<IBlobStorageService>();
        blobs.Blobs[$"{BlobContainers.PrintImages}/{blobName}"] = Photo();
        var file = new Models.File { Id = Guid.NewGuid(), Path = $"{BlobContainers.PrintImages}/{blobName}", CreatedById = user.Id, UpdatedById = user.Id };
        db.Files.Add(file);
        db.PrintImages.Add(new PrintImage { PrintId = featured.Id, FileId = file.Id, IsDefault = true, ContentType = "image/jpeg", CreatedById = user.Id, UpdatedById = user.Id });
        await db.SaveChangesAsync(Ct);
        return (user, featured, $"{BlobContainers.PrintImages}/{blobName}");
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

    private async Task<string> PublishAsync(User user)
    {
        var url = (await (await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = true }))
            .Content.ReadFromJsonAsync<RecapVisibilityDto>(Ct))!.PublicUrl!;
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private InMemoryBlobStorageService Blobs => (InMemoryBlobStorageService)_factory.Services.GetRequiredService<IBlobStorageService>();

    // Review Focus 3: a featured print that is not Public never reaches the public image.
    [Fact]
    public async Task Social_PrivateFeaturedPrint_ImageNotLoaded()
    {
        var (user, _, photoPath) = await SeedAsync(Print.PrintViewStatus.Private);
        var slug = await PublishAsync(user);
        Blobs.OpenedPaths.Clear();

        var response = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image?v=1", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(photoPath, Blobs.OpenedPaths);
    }

    [Fact]
    public async Task Social_PublicFeaturedPrint_IsLoaded_ThenCached()
    {
        var (user, _, photoPath) = await SeedAsync(Print.PrintViewStatus.Public);
        var slug = await PublishAsync(user);
        Blobs.OpenedPaths.Clear();

        var first = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains(photoPath, Blobs.OpenedPaths);
        Assert.Contains(Blobs.Blobs.Keys, k => k.StartsWith($"{YearRecapImageStore.Container}/{user.Id}/2026/social-", StringComparison.Ordinal) && k.EndsWith("-public.jpg", StringComparison.Ordinal));

        Blobs.OpenedPaths.Clear();
        var second = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct);
        Assert.Equal(await first.Content.ReadAsByteArrayAsync(Ct), await second.Content.ReadAsByteArrayAsync(Ct));
        Assert.DoesNotContain(photoPath, Blobs.OpenedPaths);
    }

    [Fact]
    public async Task Social_FeaturedPrintMadePrivateLater_GetsANewImageWithoutIt()
    {
        var (user, featured, photoPath) = await SeedAsync(Print.PrintViewStatus.Public);
        var slug = await PublishAsync(user);
        var withPhoto = await (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct)).Content.ReadAsByteArrayAsync(Ct);

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints.Where(p => p.Id == featured.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ViewStatus, Print.PrintViewStatus.Private), Ct);
        }
        Blobs.OpenedPaths.Clear();
        var without = await (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct)).Content.ReadAsByteArrayAsync(Ct);

        Assert.NotEqual(withPhoto, without);
        Assert.DoesNotContain(photoPath, Blobs.OpenedPaths);
    }

    [Fact]
    public async Task Social_CacheHeaders_PublicHour_StoryPrivate()
    {
        var (user, _, photoPath) = await SeedAsync(Print.PrintViewStatus.Private);
        var slug = await PublishAsync(user);

        var social = await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct);
        Assert.Equal("public, max-age=3600", social.Headers.CacheControl!.ToString());
        Assert.Equal("image/jpeg", social.Content.Headers.ContentType!.MediaType);

        Blobs.OpenedPaths.Clear();
        var story = await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026/story-image");
        Assert.Equal(HttpStatusCode.OK, story.StatusCode);
        Assert.True(story.Headers.CacheControl!.Private);
        Assert.Equal("image/png", story.Content.Headers.ContentType!.MediaType);
        // The story is the owner's own: their private print of the year is on it.
        Assert.Contains(photoPath, Blobs.OpenedPaths);
        using var codec = Decode(await story.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(1920, codec.Info.Height);
    }

    [Fact]
    public async Task Social_UnknownSlug_404_AndPrivateSlug_404()
    {
        var (user, _, _) = await SeedAsync(Print.PrintViewStatus.Public);
        var slug = await PublishAsync(user);
        await SendAsync(user, HttpMethod.Put, "/api/YearRecaps/2026/visibility", new { isPublic = false });

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync("/api/YearRecaps/public/zzzzzzzzzz/social-image", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct)).StatusCode);
    }

    [Fact]
    public async Task Story_WithoutRecap_404()
    {
        using var scope = _factory.Services.CreateScope();
        var user = await EmailTestData.CreateUserAsync(scope.ServiceProvider.GetRequiredService<PrintLogContext>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(user, HttpMethod.Get, "/api/YearRecaps/2026/story-image")).StatusCode);
    }

    [Fact]
    public async Task DeletingUser_RemovesTheirImages()
    {
        var (user, _, _) = await SeedAsync(Print.PrintViewStatus.Public);
        var slug = await PublishAsync(user);
        await _factory.CreateClient().GetAsync($"/api/YearRecaps/public/{slug}/social-image", Ct);
        var prefix = $"{YearRecapImageStore.Container}/{user.Id}/";
        Assert.Contains(Blobs.Blobs.Keys, k => k.StartsWith(prefix, StringComparison.Ordinal));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        await scope.ServiceProvider.GetRequiredService<IUserDeletionService>()
            .DeleteAllDataForUser(await db.Users.SingleAsync(u => u.Id == user.Id, Ct));

        Assert.DoesNotContain(Blobs.Blobs.Keys, k => k.StartsWith(prefix, StringComparison.Ordinal));
        Assert.Contains(prefix, Blobs.ListedPrefixes);
    }
}

/// <summary>
/// Writes sample share images for a visual check. Opt-in: set <c>YEAR_RECAP_PREVIEW</c> to an
/// output folder (for example <c>D:\Temp\year-recap</c>).
/// </summary>
public class YearRecapImagePreviewWriter
{
    [Fact]
    public async Task WritePreviews()
    {
        var folder = Environment.GetEnvironmentVariable("YEAR_RECAP_PREVIEW");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(folder), "Set YEAR_RECAP_PREVIEW to a folder to write year recap image previews.");
        Directory.CreateDirectory(folder!);

        var samples = new (string Name, RecapImageModel Model)[]
        {
            ("photo", YearRecapImageTests.Model(YearRecapImageTests.Photo())),
            ("portrait-photo", YearRecapImageTests.Model(YearRecapImageTests.Photo(900, 1600)) with { PersonaKey = PersonaRules.NightShift, PersonaTitle = "The Night Shift" }),
            ("no-photo", YearRecapImageTests.Model() with { PersonaKey = PersonaRules.MaterialPurist, PersonaTitle = "PETG Purist" }),
            ("long-name", YearRecapImageTests.Model(YearRecapImageTests.Photo(), name: "Maximilian Alexander von Habsburg-Lothringen the Third")),
            ("cyrillic-name", YearRecapImageTests.Model(name: "Елена Прохорова 🖨️")),
            ("cjk-name", YearRecapImageTests.Model(name: "山田 太郎")),
            ("empty", new RecapImageModel("", 2026, PersonaRules.Maker, "The Maker", 1, 0.5, 3, [], null)),
        };

        foreach (var (name, model) in samples)
        {
            await System.IO.File.WriteAllBytesAsync(Path.Combine(folder!, $"story-{name}.png"), YearRecapImageRenderer.Render(model, RecapImageKind.Story), TestContext.Current.CancellationToken);
            await System.IO.File.WriteAllBytesAsync(Path.Combine(folder!, $"social-{name}.jpg"), YearRecapImageRenderer.Render(model, RecapImageKind.Social), TestContext.Current.CancellationToken);
        }
    }
}
