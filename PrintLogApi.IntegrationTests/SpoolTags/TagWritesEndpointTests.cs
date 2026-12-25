using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.DTOs.SpoolTags;
using Xunit;

namespace PrintLogApi.IntegrationTests.SpoolTags;

/// <summary>Writing a spool's tag: GET tag-write-options, POST tag-writes, POST tag-writes/confirm.</summary>
public class TagWritesEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string BlankFixture = "blank-ev1-0416C55A061F91";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _httpClient;

    public TagWritesEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _httpClient = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RandomUid() => "04" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));

    // ---- options ----

    [Fact]
    public async Task Options_ListBothFormats_WithAPreview_AndOpenSpoolForAUserWithNoAce()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");

        var options = await GetJsonAsync($"/api/Filaments/{spool.Id}/tag-write-options", user);

        Assert.Equal("openspool", options.GetProperty("recommendedFormat").GetString());
        var formats = options.GetProperty("formats").EnumerateArray().ToList();
        Assert.Equal(["anycubic-ace", "openspool"], formats.Select(f => f.GetProperty("format").GetString()));
        var ace = formats[0];
        Assert.Equal("PLA", ace.GetProperty("reading").GetProperty("materialType").GetString());
        Assert.Equal("FF7F32", ace.GetProperty("reading").GetProperty("colors")[0].GetString());
        Assert.Contains("hotendMinC", ace.GetProperty("defaulted").EnumerateArray().Select(d => d.GetString()));
        Assert.NotEmpty(ace.GetProperty("notes").EnumerateArray());
    }

    [Fact]
    public async Task Options_RecommendAnycubic_ForAUserWithAKobra3()
    {
        var user = await CreateUserAsync();
        await AddPrinterAsync(user, "Anycubic", "Kobra 3 Combo");
        var spool = await CreateFilamentAsync(user, "FF7F32");

        var options = await GetJsonAsync($"/api/Filaments/{spool.Id}/tag-write-options", user);

        Assert.Equal("anycubic-ace", options.GetProperty("recommendedFormat").GetString());
    }

    [Fact]
    public async Task Options_ForASpoolWithNoColor_CarryTheRefusal()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, colorHex: null);

        var options = await GetJsonAsync($"/api/Filaments/{spool.Id}/tag-write-options", user);

        Assert.All(options.GetProperty("formats").EnumerateArray(), f =>
        {
            Assert.Equal("missing-color", f.GetProperty("refusal").GetString());
            Assert.Equal(JsonValueKind.Null, f.GetProperty("reading").ValueKind);
        });
    }

    [Fact]
    public async Task Options_AnotherUsersSpool_Is403_AndAnUnknownSpoolIs404()
    {
        var owner = await CreateUserAsync();
        var spool = await CreateFilamentAsync(owner, "FF7F32");
        var stranger = await CreateUserAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, $"/api/Filaments/{spool.Id}/tag-write-options", stranger)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/Filaments/{Guid.NewGuid()}/tag-write-options", owner)).StatusCode);
    }

    // ---- prepare ----

    [Fact]
    public async Task Prepare_ABlankTag_ReturnsTheAnycubicPages()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");

        var plan = await PrepareAsync(user, spool.Id, Request("anycubic-ace", RandomUid(), BlankFixture));

        Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
        var body = await plan.Content.ReadFromJsonAsync<TagWritePlanDto>(Web, Ct);
        Assert.Equal(Enumerable.Range(4, 28), body!.Pages!.Select(p => p.Page));
        Assert.Equal("7B006500", body.Pages![0].Data);
        Assert.All(body.Pages!, p => Assert.Matches("^[0-9A-F]{8}$", p.Data));
    }

    [Fact]
    public async Task Prepare_AFactoryAnycubicTag_Is422ManufacturerTag()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");

        var response = await PrepareAsync(user, spool.Id, Request("anycubic-ace", "539D1881020001", "anycubic-539D1881020001"));

        await AssertRefusedAsync(response, "manufacturer-tag");
    }

    [Fact]
    public async Task Prepare_UnknownData_Is422_UntilTheUserConfirmsTheOverwrite()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");
        var data = Convert.FromBase64String(TagFixtures.Load(BlankFixture).Memory!.Data!);
        byte[] url = [0x03, 0x0A, 0xD1, 0x01, 0x06, 0x55, 0x04, 0x61, 0x2E, 0x63, 0x6F, 0x6D, 0xFE];
        url.CopyTo(data, 16);
        var request = new TagWriteRequest
        {
            Format = "anycubic-ace",
            Uid = RandomUid(),
            Memory = new TagMemoryDto { Kind = "type2", Data = Convert.ToBase64String(data) },
        };

        await AssertRefusedAsync(await PrepareAsync(user, spool.Id, request), "unknown-data");

        request.OverwriteUnknown = true;
        Assert.Equal(HttpStatusCode.OK, (await PrepareAsync(user, spool.Id, request)).StatusCode);
    }

    [Fact]
    public async Task Prepare_AnUnknownFormat_Is422()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");

        await AssertRefusedAsync(await PrepareAsync(user, spool.Id, Request("bambu", RandomUid(), BlankFixture)), "unknown-format");
    }

    [Fact]
    public async Task Prepare_AMalformedUid_Is400()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");

        Assert.Equal(HttpStatusCode.BadRequest, (await PrepareAsync(user, spool.Id, Request("openspool", "xyz", BlankFixture))).StatusCode);
    }

    [Fact]
    public async Task Prepare_AnotherUsersSpool_Is403()
    {
        var owner = await CreateUserAsync();
        var spool = await CreateFilamentAsync(owner, "FF7F32");
        var stranger = await CreateUserAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await PrepareAsync(stranger, spool.Id, Request("anycubic-ace", RandomUid(), BlankFixture))).StatusCode);
    }

    // ---- confirm ----

    [Fact]
    public async Task Confirm_LinksTheWrittenTag_SoAReadResolvesToTheSpool_AndIsIdempotent()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");
        var uid = RandomUid();
        var written = await WriteAsync(user, spool.Id, "anycubic-ace", uid);

        var first = await ConfirmAsync(user, spool.Id, "anycubic-ace", uid, written);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var tag = await first.Content.ReadFromJsonAsync<FilamentTagDetailDto>(Web, Ct);
        Assert.Equal("anycubic-ace", tag!.Format);
        Assert.Equal("PLA", tag.Reading!.MaterialType);

        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(user, spool.Id, "anycubic-ace", uid, written)).StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var stored = Assert.Single(await db.FilamentTags.AsNoTracking().Where(t => t.FilamentId == spool.Id).ToListAsync(Ct));
        Assert.Equal(uid, stored.Uid);
        Assert.Equal("anycubic-ace", stored.Format);

        var read = await SendAsync(HttpMethod.Post, "/api/Filaments/tag-reads", user,
            new TagReadRequest { Uid = uid, Memory = new TagMemoryDto { Kind = "type2", Data = Convert.ToBase64String(written) } });
        var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("linked", body.GetProperty("status").GetString());
        Assert.Equal(spool.Id, body.GetProperty("filament").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Confirm_AnOpenSpoolTag_Links()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "00FF00");
        var uid = RandomUid();
        var written = await WriteAsync(user, spool.Id, "openspool", uid, Blank215());

        var response = await ConfirmAsync(user, spool.Id, "openspool", uid, written);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Confirm_AReadBackThatIsNotTheFormatWritten_Is422VerifyFailed()
    {
        var user = await CreateUserAsync();
        var spool = await CreateFilamentAsync(user, "FF7F32");
        var blank = Convert.FromBase64String(TagFixtures.Load(BlankFixture).Memory!.Data!);

        await AssertRefusedAsync(await ConfirmAsync(user, spool.Id, "anycubic-ace", RandomUid(), blank), "verify-failed");
    }

    [Fact]
    public async Task Prepare_ATagOnAnotherOfTheUsersSpools_Is409_BeforeAnythingIsWritten()
    {
        var user = await CreateUserAsync();
        var first = await CreateFilamentAsync(user, "FF7F32");
        var second = await CreateFilamentAsync(user, "1E88E5");
        var uid = RandomUid();
        var written = await WriteAsync(user, first.Id, "anycubic-ace", uid);
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(user, first.Id, "anycubic-ace", uid, written)).StatusCode);

        var response = await PrepareAsync(user, second.Id, new TagWriteRequest
        {
            Format = "anycubic-ace",
            Uid = uid,
            Memory = new TagMemoryDto { Kind = "type2", Data = Convert.ToBase64String(written) },
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(first.Id, problem.GetProperty("filamentId").GetGuid());
    }

    [Fact]
    public async Task Confirm_ATagOnAnotherOfTheUsersSpools_Is409()
    {
        var user = await CreateUserAsync();
        var first = await CreateFilamentAsync(user, "FF7F32");
        var second = await CreateFilamentAsync(user, "FF7F32");
        var uid = RandomUid();
        var written = await WriteAsync(user, first.Id, "anycubic-ace", uid);
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(user, first.Id, "anycubic-ace", uid, written)).StatusCode);

        var response = await ConfirmAsync(user, second.Id, "anycubic-ace", uid, written);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(first.Id, problem.GetProperty("filamentId").GetGuid());
    }

    [Fact]
    public void TheWriteActions_CapTheRequestBodyAt16Kb()
    {
        foreach (var name in new[] { "PrepareTagWrite", "ConfirmTagWrite" })
        {
            var action = typeof(PrintLogApi.Controllers.FilamentsController).GetMethod(name);
            var limit = Assert.Single(action!.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute), false));
            Assert.Equal(16_384, ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)limit).MaxRequestBodySize);
        }
    }

    // ---- helpers ----

    private static TagWriteRequest Request(string format, string uid, string fixture)
    {
        return new TagWriteRequest { Format = format, Uid = uid, Memory = TagFixtures.Load(fixture).Memory };
    }

    private static byte[] Blank215()
    {
        var data = new byte[540];
        Convert.FromBase64String(TagFixtures.Load(BlankFixture).Memory!.Data!).AsSpan(0, 16).CopyTo(data);
        data[14] = 0x3E;
        data[16] = 0x03;
        data[18] = 0xFE;
        data[131 * 4 + 3] = 0xFF; // AUTH0: no password
        return data;
    }

    /// <summary>Prepares a write onto a blank tag and applies the pages, as the app would; returns the tag's new memory.</summary>
    private async Task<byte[]> WriteAsync(string user, Guid spoolId, string format, string uid, byte[]? blank = null)
    {
        var memory = blank ?? Convert.FromBase64String(TagFixtures.Load(BlankFixture).Memory!.Data!);
        var response = await PrepareAsync(user, spoolId, new TagWriteRequest
        {
            Format = format,
            Uid = uid,
            Memory = new TagMemoryDto { Kind = "type2", Data = Convert.ToBase64String(memory) },
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var plan = await response.Content.ReadFromJsonAsync<TagWritePlanDto>(Web, Ct);
        foreach (var page in plan!.Pages!)
        {
            Convert.FromHexString(page.Data!).CopyTo(memory, page.Page * 4);
        }

        return memory;
    }

    private Task<HttpResponseMessage> PrepareAsync(string user, Guid spoolId, TagWriteRequest body)
    {
        return SendAsync(HttpMethod.Post, $"/api/Filaments/{spoolId}/tag-writes", user, body);
    }

    private Task<HttpResponseMessage> ConfirmAsync(string user, Guid spoolId, string format, string uid, byte[] memory)
    {
        return SendAsync(HttpMethod.Post, $"/api/Filaments/{spoolId}/tag-writes/confirm", user, new TagWriteConfirmRequest
        {
            Format = format,
            Uid = uid,
            Memory = new TagMemoryDto { Kind = "type2", Data = Convert.ToBase64String(memory) },
        });
    }

    private async Task AssertRefusedAsync(HttpResponseMessage response, string code)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {text}");
        var problem = JsonDocument.Parse(text).RootElement;
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("detail").GetString()));
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string user, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user);
        return _httpClient.SendAsync(request, Ct);
    }

    private async Task<JsonElement> GetJsonAsync(string url, string user)
    {
        var response = await SendAsync(HttpMethod.Get, url, user);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<FilamentDetailDto> CreateFilamentAsync(string user, string? colorHex)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/Filaments", user, new AddFilamentDto
        {
            DisplayName = $"Tag write spool {Guid.NewGuid():N}",
            Brand = "Polymaker",
            MaterialType = "PLA",
            ColorName = "Test",
            ColorHex = colorHex,
            Colors = colorHex is null ? [] : [colorHex],
            DiameterMm = 1.75,
            InitialNominalWeightMg = 1_000_000,
            MaterialDensityGramPerCubicCm = 1.24,
            IsActive = true,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<FilamentDetailDto>(Web, Ct))!;
    }

    private async Task<string> CreateUserAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|tag-writes-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user.OAuthUserId;
    }

    private async Task AddPrinterAsync(string oauthUserId, string make, string model)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await db.Users.SingleAsync(u => u.OAuthUserId == oauthUserId, Ct);
        db.Printers.Add(new Printer { UserId = user.Id, Make = make, Model = model, Name = model, IsActive = true });
        await db.SaveChangesAsync(Ct);
    }
}
