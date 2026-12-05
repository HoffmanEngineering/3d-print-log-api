using PrintLogApi.Exceptions;
using PrintLogApi.IntegrationTests.Controllers;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Services;
using PrintLogApi.Services.Spoolman;
using PrintLogApi.Workspaces;
using SkiaSharp;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Spec section 8 at the enforcement sites: the plan of the workspace a resource is in decides
/// its limits, not the plan of the person who owns or uploads it. Each test puts a resource in
/// a shared workspace whose plan differs from its owner's, so a site still asking about the
/// user gives the other answer.
/// </summary>
public class WorkspacePlanLimitSiteTests(SpoolmanConnectionsTests.Factory factory)
    : IClassFixture<SpoolmanConnectionsTests.Factory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PrinterImage_FreeOwner_InACompedWorkspace_GetsTheProCap()
    {
        var owner = await NewUserAsync(pro: false);
        var workspace = await NewSharedAsync(owner, comped: true);
        var printer = await NewPrinterAsync(owner, workspace);

        for (var i = 0; i <= SubscriptionLimits.FreeMaxImages; i++)
        {
            await AddPrinterImageAsync(printer, owner);
        }
    }

    [Fact]
    public async Task PrinterImage_ProOwner_InAnUnsponsoredWorkspace_GetsTheFreeCap()
    {
        var owner = await NewUserAsync(pro: true);
        var workspace = await NewSharedAsync(owner, comped: false);
        var printer = await NewPrinterAsync(owner, workspace);

        for (var i = 0; i < SubscriptionLimits.FreeMaxImages; i++)
        {
            await AddPrinterImageAsync(printer, owner);
        }

        await Assert.ThrowsAsync<ArgumentException>(() => AddPrinterImageAsync(printer, owner));
    }

    [Fact]
    public async Task Attachment_FreeOwner_InACompedWorkspace_GetsAnUploadUrl()
    {
        var owner = await NewUserAsync(pro: false);
        var workspace = await NewSharedAsync(owner, comped: true);
        var printer = await NewPrinterAsync(owner, workspace);
        var print = await NewPrintAsync(owner, printer);

        using var scope = factory.Services.CreateScope();
        var attachments = scope.ServiceProvider.GetRequiredService<IFileAttachmentService>();

        var response = await attachments.GetUploadUrlAsync(print, owner, new GetUploadUrlRequest
        {
            FileName = "part.3mf",
            ContentType = "application/octet-stream",
            SizeBytes = 1024,
        });

        Assert.NotNull(response.SasUrl);
    }

    [Fact]
    public async Task Attachment_ProOwner_InAnUnsponsoredWorkspace_IsRefused()
    {
        var owner = await NewUserAsync(pro: true);
        var workspace = await NewSharedAsync(owner, comped: false);
        var printer = await NewPrinterAsync(owner, workspace);
        var print = await NewPrintAsync(owner, printer);

        using var scope = factory.Services.CreateScope();
        var attachments = scope.ServiceProvider.GetRequiredService<IFileAttachmentService>();

        await Assert.ThrowsAsync<ForbiddenException>(() => attachments.GetUploadUrlAsync(print, owner, new GetUploadUrlRequest
        {
            FileName = "part.3mf",
            ContentType = "application/octet-stream",
            SizeBytes = 1024,
        }));
    }

    [Fact]
    public async Task Spoolman_FreeOwner_InACompedWorkspace_ConnectsASecondPrinter()
    {
        var owner = await NewUserAsync(pro: false);
        var workspace = await NewSharedAsync(owner, comped: true);
        var first = await NewPrinterAsync(owner, workspace);
        var second = await NewPrinterAsync(owner, workspace);

        using var scope = factory.Services.CreateScope();
        var connections = scope.ServiceProvider.GetRequiredService<ISpoolmanConnectionService>();

        Assert.NotNull(await connections.CreateAsync(owner, first, "https://api.example.test", Ct));
        Assert.NotNull(await connections.CreateAsync(owner, second, "https://api.example.test", Ct));
    }

    private async Task AddPrinterImageAsync(long printerId, long userId)
    {
        using var scope = factory.Services.CreateScope();
        var images = scope.ServiceProvider.GetRequiredService<IPrinterImageService>();
        using var png = MakePng();
        await images.AddImageAsync(printerId, png, TestCallers.For(scope.ServiceProvider, userId), Ct);
    }

    private static MemoryStream MakePng()
    {
        using var bitmap = new SKBitmap(40, 40);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.SeaGreen);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return new MemoryStream(data.ToArray()) { Position = 0 };
    }

    private async Task<long> NewUserAsync(bool pro)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-site-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);
        if (pro)
        {
            db.Subscriptions.Add(new Subscription { UserId = user.Id, Status = SubscriptionStatus.Active, Plan = SubscriptionPlan.ProMonthly, CreatedById = user.Id, UpdatedById = user.Id });
            await db.SaveChangesAsync(Ct);
        }

        return user.Id;
    }

    private async Task<long> NewSharedAsync(long creatorId, bool comped)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var workspace = new Workspace
        {
            Kind = WorkspaceKind.Shared,
            Name = "Print farm",
            CreatedById = creatorId,
            CompedUntil = comped ? DateTimeOffset.UtcNow.AddDays(30) : null,
            CreatedDate = DateTime.UtcNow,
        };
        db.Workspaces.Add(workspace);
        db.Memberships.Add(new Membership { Workspace = workspace, UserId = creatorId, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow, NotifyPrinterEvents = true });
        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }

    private async Task<long> NewPrinterAsync(long ownerId, long workspaceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var printer = new Printer
        {
            Name = $"Farm printer {Guid.NewGuid():N}",
            Make = "Prusa",
            Model = "MK4",
            UserId = ownerId,
            WorkspaceId = workspaceId,
            IsActive = true,
        };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    }

    private async Task<long> NewPrintAsync(long ownerId, long printerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var print = new Print
        {
            Title = "Bracket",
            PrinterId = printerId,
            CreatedById = ownerId,
            UpdatedById = ownerId,
            Status = Print.PrintStatus.Success,
        };
        db.Prints.Add(print);
        await db.SaveChangesAsync(Ct);
        return print.Id;
    }
}
