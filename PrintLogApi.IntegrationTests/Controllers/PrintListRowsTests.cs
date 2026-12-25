using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.IntegrationTests.Sync;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Print;
using Xunit;
using static PrintLogApi.IntegrationTests.Controllers.PublicReadSeed;

namespace PrintLogApi.IntegrationTests.Controllers;

/// <summary>
/// What the print list and the grouped feed read for a page of prints: the columns a row shows,
/// not the notes, and the number of comments.
/// </summary>
public class PrintListRowsTests(SyncTestFactory factory) : IClassFixture<SyncTestFactory>
{
    private const string NotesMarker = "print-notes-the-list-never-shows";

    private readonly HttpClient _client = factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<JsonElement> FlatRowAsync(Owner owner, Caller caller = Caller.Owner)
    {
        var page = await GetJsonAsync(
            _client, $"/api/Prints/summary?PageNumber=1&PageSize=10&userId={owner.User.Id}", caller, owner);
        return page.GetProperty("items").EnumerateArray().Single();
    }

    private async Task<JsonElement> GroupedRowAsync(Owner owner)
    {
        var page = await GetJsonAsync(_client, "/api/Prints/grouped?PageNumber=1&PageSize=10", Caller.Owner, owner);
        return page.GetProperty("items").EnumerateArray().Single().GetProperty("print");
    }

    /// <summary>The list's shape, mapped from the whole print with everything it could need loaded.</summary>
    private async Task<JsonElement> MappedFromTheWholePrintAsync(long printId)
    {
        using var scope = factory.Services.CreateScope();
        var print = await scope.ServiceProvider.GetRequiredService<PrintLogContext>().Prints
            .Include(p => p.Printer).ThenInclude(p => p.Category!).ThenInclude(c => c.MaterialCategory)
            .Include(p => p.FilamentUsage!).ThenInclude(u => u.Filament!).ThenInclude(f => f.MaterialCategory)
            .Include(p => p.Images)
            .Include(p => p.Project)
            .AsNoTracking()
            .SingleAsync(p => p.Id == printId, Ct);
        var dto = scope.ServiceProvider.GetRequiredService<IMapper>().Map<PrintSummaryDTO>(print);
        // The copy MVC writes with (docs/agents/api-contract.md): without the encoder, the
        // generated fast path writes instead, and it leaves out a spool's source.
        var options = new JsonSerializerOptions(
            scope.ServiceProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return JsonSerializer.SerializeToElement(dto, options);
    }

    /// <summary>A print with a value in every column and an entry in every collection a row can show.</summary>
    private async Task<(Owner Owner, long PrintId)> FullPrintAsync(bool inProject)
    {
        var owner = await OwnerAsync(factory);
        Guid? projectId = inProject ? await ProjectAsync(factory, owner, Project.ProjectViewStatus.Public, "Voron") : null;
        var printId = (await PrintAsync(factory, owner, projectId: projectId)).Id;

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var print = await db.Prints.SingleAsync(p => p.Id == printId, Ct);
        print.Notes = NotesMarker;
        print.EstimatedPrintTimeInSeconds = 6000;
        print.EstimatedFilamentUsageMg = 700;
        print.FilamentUsageMg = 800;
        print.ExternalSource = "home-assistant";
        print.ExternalId = "job-17";
        var printer = await db.Printers.SingleAsync(p => p.Id == owner.Printer.Id, Ct);
        printer.Category = await db.PrinterCategories.FirstAsync(c => c.MaterialCategoryNickname != null, Ct);
        foreach (var isDefault in new[] { false, true })
        {
            db.PrintImages.Add(new PrintImage
            {
                PrintId = printId,
                IsDefault = isDefault,
                DisplayOrder = isDefault ? 1 : 0,
                CreatedById = owner.User.Id,
                UpdatedById = owner.User.Id,
                File = new Models.File
                {
                    Path = $"{Guid.NewGuid():N}.webp",
                    CreatedById = owner.User.Id,
                    UpdatedById = owner.User.Id,
                },
            });
        }
        await db.SaveChangesAsync(Ct);
        return (owner, printId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AListRow_IsWhatTheWholePrintMapsTo(bool grouped)
    {
        // The grouped feed shows a print in a project inside the project's own row.
        var (owner, printId) = await FullPrintAsync(inProject: !grouped);

        var row = grouped ? await GroupedRowAsync(owner) : await FlatRowAsync(owner);

        var expected = await MappedFromTheWholePrintAsync(printId);
        Assert.True(JsonElement.DeepEquals(expected, row), $"Expected {expected}\nActual   {row}");
        // The seed must reach the parts that are easiest to lose.
        Assert.NotEqual(0, row.GetProperty("defaultPrintImageId").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("printer").GetProperty("category").ValueKind);
        Assert.Equal(2, row.GetProperty("filamentUsage").GetArrayLength());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLists_DoNotReadThePrintsNotes(bool grouped)
    {
        var (owner, _) = await FullPrintAsync(inProject: false);
        factory.Commands.Clear();

        _ = grouped ? await GroupedRowAsync(owner) : await FlatRowAsync(owner);

        var reads = factory.Commands.Recorded.Where(c => c.Contains("\"Title\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(reads);
        Assert.DoesNotContain(reads, c => c.Contains("\"p\".\"Notes\"", StringComparison.Ordinal));
        // Counted by the database, in the same read as the print.
        Assert.Contains(reads, c => c.Contains("\"PrintComments\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BothLists_CountComments_AndFollowThemAsTheyComeAndGo()
    {
        var owner = await OwnerAsync(factory);
        var other = await OtherUserAsync(factory);
        var print = await PrintAsync(factory, owner);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.Prints.Where(p => p.Id == print.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.AllowComments, true), Ct);
        }

        // Read first, so each change has to replace a kept page.
        await AssertCountAsync(owner, 0);

        var first = await CommentAsync(print.Id, other);
        await AssertCountAsync(owner, 1);
        await CommentAsync(print.Id, owner.User);
        await AssertCountAsync(owner, 2);

        var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/Prints/{print.Id}/comment/{first}");
        delete.Headers.Add(TestAuthHandler.TestUserIdHeader, other.OAuthUserId);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(delete, Ct)).StatusCode);
        await AssertCountAsync(owner, 1);
    }

    private async Task AssertCountAsync(Owner owner, int expected)
    {
        Assert.Equal(expected, (await FlatRowAsync(owner)).GetProperty("commentCount").GetInt32());
        Assert.Equal(expected, (await FlatRowAsync(owner, Caller.Anonymous)).GetProperty("commentCount").GetInt32());
        Assert.Equal(expected, (await GroupedRowAsync(owner)).GetProperty("commentCount").GetInt32());
    }

    private async Task<long> CommentAsync(long printId, User by)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/Prints/{printId}/comment")
        {
            Content = JsonContent.Create(new { body = "Nice print" }),
        };
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, by.OAuthUserId);
        var response = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt64();
    }
}
