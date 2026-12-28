using System.Net;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Print;
using PrintLogApi.Models.DTOs.Project;
using PrintLogApi.Workspaces;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 10: projects belong to a workspace. Lists and creates use the active workspace, a member
/// edits the projects they created and an Admin any of them, and a print's project must be in the
/// print's printer's workspace (spec sections 4 and 5). Phase 0 keeps today's status codes.
/// </summary>
public class ProjectWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostProject_SetsActiveWorkspaceId()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);

        var inShared = await PostProjectAsync(owner, shared);
        var inPersonal = await PostProjectAsync(owner, workspaceId: null);

        Assert.Equal(shared, await WorkspaceOfAsync(inShared));
        Assert.Equal(owner.PersonalWorkspaceId, await WorkspaceOfAsync(inPersonal));
    }

    [Fact]
    public async Task PostProject_AsViewerInSharedWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));

        var response = await _kit.SendAsync(viewer, HttpMethod.Post, "/api/Projects", new AddProjectDto { Name = "Not allowed" }, shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProjectList_ListsOnlyActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalProject = await SeedProjectAsync(owner, owner.PersonalWorkspaceId);
        var sharedProject = await SeedProjectAsync(owner, shared);

        Assert.Equal([personalProject], await ListIdsAsync(owner, workspaceId: null));
        Assert.Equal([sharedProject], await ListIdsAsync(owner, shared));
        Assert.Equal([sharedProject], await ListIdsAsync(member, shared));
    }

    [Fact]
    public async Task ProjectLookup_ListsOnlyActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var personalProject = await SeedProjectAsync(owner, owner.PersonalWorkspaceId);
        var sharedProject = await SeedProjectAsync(owner, shared);

        Assert.Equal([personalProject], await LookupIdsAsync(owner, workspaceId: null));
        Assert.Equal([sharedProject], await LookupIdsAsync(owner, shared));
        Assert.Equal([sharedProject], await LookupIdsAsync(member, shared));
    }

    [Fact]
    public async Task ProjectPrints_ShowAMemberEveryPrint_WhicheverWorkspaceIsActive()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member), (viewer, WorkspaceRole.Viewer));
        var printer = await SeedPrinterAsync(owner, shared);
        var project = await SeedProjectAsync(owner, shared);
        long[] prints = [await SeedPrintAsync(owner, printer, project), await SeedPrintAsync(member, printer, project)];

        // The viewer made neither the project nor a print in it, and the prints are private.
        foreach (var user in new[] { owner, member, viewer })
        {
            Assert.Equal(prints, await ProjectPrintIdsAsync(user, project, workspaceId: null));
            Assert.Equal(prints, await ProjectPrintIdsAsync(user, project, shared));
        }

        // Reading another workspace's project must not fill the cache for the caller's own list.
        var own = await _kit.SendAsync(owner, HttpMethod.Get, $"/api/Prints/summary?PageSize=100&SortColumn=2&SortDirection=2&filterByProjectId={project}");
        own.EnsureSuccessStatusCode();
        Assert.Empty((await own.Content.ReadFromJsonAsync<PagedList<PrintSummaryDTO>>(Ct))!.Items);
    }

    [Fact]
    public async Task ProjectPrints_OfAPrivateProject_AreForbiddenToANonMember()
    {
        var owner = await _kit.NewUserAsync();
        var outsider = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var project = await SeedProjectAsync(owner, shared);

        var response = await _kit.SendAsync(outsider, HttpMethod.Get, $"/api/Projects/{project}/prints");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProjectPrints_OfAPublicProject_ShowANonMemberThePublicOnes()
    {
        var owner = await _kit.NewUserAsync();
        var outsider = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var printer = await SeedPrinterAsync(owner, shared);
        var project = await SeedProjectAsync(owner, shared);
        await SeedPrintAsync(owner, printer, project);
        var visible = await SeedPrintAsync(owner, printer, project);
        await _kit.WithDbAsync(db => db.Projects.Where(p => p.Id == project)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ViewStatus, Project.ProjectViewStatus.Public), Ct));
        await _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == visible)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ViewStatus, Print.PrintViewStatus.Public), Ct));

        Assert.Equal([visible], await ProjectPrintIdsAsync(outsider, project, workspaceId: null));
    }

    [Fact]
    public async Task CommentCount_IsRefreshedForEveryMember()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var printer = await SeedPrinterAsync(owner, shared);
        var print = await SeedPrintAsync(owner, printer);
        await _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == print)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AllowComments, true), Ct));
        Assert.Equal(0, await CommentCountAsync(member, shared));

        // The owner comments on their own print: only the workspace's version tells the member.
        var posted = await _kit.SendAsync(owner, HttpMethod.Post, $"/api/Prints/{print}/comment", new { body = "Nice" }, shared);
        posted.EnsureSuccessStatusCode();
        Assert.Equal(1, await CommentCountAsync(member, shared));

        var commentId = await _kit.WithDbAsync(db => db.PrintComments.Where(c => c.PrintId == print).Select(c => c.CommentId).SingleAsync(Ct));
        (await _kit.SendAsync(owner, HttpMethod.Delete, $"/api/Prints/{print}/comment/{commentId}", workspaceId: shared)).EnsureSuccessStatusCode();
        Assert.Equal(0, await CommentCountAsync(member, shared));
    }

    [Fact]
    public async Task GetProject_PrivateInSharedWorkspace_IsVisibleToAViewer()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var project = await SeedProjectAsync(owner, shared);

        var response = await _kit.SendAsync(viewer, HttpMethod.Get, $"/api/Projects/{project}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PutProject_AsMemberNotCreator_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var project = await SeedProjectAsync(owner, shared);

        var response = await _kit.SendAsync(member, HttpMethod.Put, $"/api/Projects/{project}", Rename(project, "By a member"), shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotEqual("By a member", await NameOfAsync(project));
    }

    [Fact]
    public async Task PutProject_AsMemberCreator_Succeeds()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var project = await SeedProjectAsync(member, shared);

        var response = await _kit.SendAsync(member, HttpMethod.Put, $"/api/Projects/{project}", Rename(project, "By its creator"), shared);

        Assert.True(response.IsSuccessStatusCode, $"PUT returned {(int)response.StatusCode}");
        Assert.Equal("By its creator", await NameOfAsync(project));
    }

    [Fact]
    public async Task PutProject_AsAdminNotCreator_Succeeds()
    {
        var owner = await _kit.NewUserAsync();
        var admin = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (admin, WorkspaceRole.Admin));
        var project = await SeedProjectAsync(owner, shared);

        var response = await _kit.SendAsync(admin, HttpMethod.Put, $"/api/Projects/{project}", Rename(project, "By an admin"), shared);

        Assert.True(response.IsSuccessStatusCode, $"PUT returned {(int)response.StatusCode}");
        Assert.Equal("By an admin", await NameOfAsync(project));
    }

    [Fact]
    public async Task DeleteProject_AsMemberNotCreator_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var project = await SeedProjectAsync(owner, shared);

        var response = await _kit.SendAsync(member, HttpMethod.Delete, $"/api/Projects/{project}", workspaceId: shared);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(await _kit.WithDbAsync(db => db.Projects.AnyAsync(p => p.Id == project, Ct)));
    }

    [Fact]
    public async Task AddPrint_IntoProjectFromAnotherWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalProject = await SeedProjectAsync(owner, owner.PersonalWorkspaceId);

        var body = NewPrint(sharedPrinter);
        body.ProjectId = personalProject;

        // Today's answer for a project the caller may not use: AddPrint throws DoesNotExistException
        // and nothing catches it (a 500; TestServer rethrows). Phase 0 keeps it (see the
        // cross-tenant suite).
        await Assert.ThrowsAsync<PrintLogApi.Exceptions.DoesNotExistException>(
            () => _kit.SendAsync(owner, HttpMethod.Post, "/api/Prints", body, shared));
        Assert.False(await _kit.WithDbAsync(db => db.Prints.AnyAsync(p => p.ProjectId == personalProject, Ct)));
    }

    [Fact]
    public async Task AddPrint_WithNewProjectName_CreatesItInThePrintersWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);

        var body = NewPrint(sharedPrinter);
        body.NewProjectName = $"Made with the print {Guid.NewGuid():N}";
        var response = await _kit.SendAsync(owner, HttpMethod.Post, "/api/Prints", body, shared);
        response.EnsureSuccessStatusCode();

        var workspace = await _kit.WithDbAsync(db => db.Projects.Where(p => p.Name == body.NewProjectName).Select(p => p.WorkspaceId).SingleAsync(Ct));
        Assert.Equal(shared, workspace);
    }

    [Fact]
    public async Task McpListProjects_ListsTheActiveWorkspace()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var sharedProject = await SeedProjectAsync(owner, shared);
        await SeedProjectAsync(member, member.PersonalWorkspaceId);

        using var scope = factory.Services.CreateScope();
        var callers = scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>();
        var projects = scope.ServiceProvider.GetRequiredService<PrintLogApi.Services.IProjectService>();
        var page = await projects.ListProjectsForMcp(await callers.ForUserAsync(member.Id, shared, Ct), 1, 50, null, null, Ct);

        Assert.Equal([sharedProject], page.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task PatchPrint_IntoProjectFromAnotherWorkspace_IsNotFound()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedProject = await SeedProjectAsync(owner, shared);
        var print = await SeedPrintAsync(owner, personalPrinter);

        var response = await _kit.SendAsync(owner, HttpMethod.Patch, $"/api/Prints/{print}", new PatchPrintDto { ProjectId = sharedProject });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(await ProjectOfPrintAsync(print));
    }

    [Fact]
    public async Task PatchPrint_MovingToAPrinterOutsideItsProjectsWorkspace_IsRefused()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedPrinter = await SeedPrinterAsync(owner, shared);
        var personalProject = await SeedProjectAsync(owner, owner.PersonalWorkspaceId);
        var print = await SeedPrintAsync(owner, personalPrinter, personalProject);

        var response = await _kit.SendAsync(owner, HttpMethod.Patch, $"/api/Prints/{print}", new PatchPrintDto { PrinterId = sharedPrinter });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(personalPrinter, await _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == print).Select(p => p.PrinterId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task BulkUpdate_IntoProjectFromAnotherWorkspace_FailsThePrint()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedProject = await SeedProjectAsync(owner, shared);
        var print = await SeedPrintAsync(owner, personalPrinter);

        var response = await _kit.SendAsync(owner, HttpMethod.Post, "/api/Prints/bulk-update",
            new BulkUpdatePrintsDto { PrintIds = [print], ProjectId = sharedProject });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<BulkPrintResultDto>(Ct);

        Assert.Empty(result!.Succeeded);
        Assert.Equal("Forbidden", Assert.Single(result.Failed).Reason);
        Assert.Null(await ProjectOfPrintAsync(print));
    }

    [Fact]
    public async Task BulkUpdate_IntoProjectOutsideTheCallersWorkspaces_IsRejected()
    {
        var owner = await _kit.NewUserAsync();
        var stranger = await _kit.NewUserAsync();
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var strangersProject = await SeedProjectAsync(stranger, stranger.PersonalWorkspaceId);
        var print = await SeedPrintAsync(owner, personalPrinter);

        var response = await _kit.SendAsync(owner, HttpMethod.Post, "/api/Prints/bulk-update",
            new BulkUpdatePrintsDto { PrintIds = [print], ProjectId = strangersProject });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task McpCreatePrint_IntoProjectFromAnotherWorkspace_IsNotFound()
    {
        var owner = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner);
        var personalPrinter = await SeedPrinterAsync(owner, owner.PersonalWorkspaceId);
        var sharedProject = await SeedProjectAsync(owner, shared);

        using var scope = factory.Services.CreateScope();
        var prints = scope.ServiceProvider.GetRequiredService<PrintLogApi.Services.IPrintService>();
        var ex = await Assert.ThrowsAsync<PrintLogApi.Mcp.McpToolException>(() => prints.CreatePrintForMcp(
            owner.Id, "Cross-workspace", personalPrinter, Print.PrintStatus.Success, null, null, null,
            null, sharedProject, null, null, Print.PrintViewStatus.Private, false, false, [], $"k-{Guid.NewGuid():N}", Ct));
        Assert.Equal("Project not found.", ex.Message);
    }

    [Fact]
    public async Task PrivateProjectImage_IsVisibleToAWorkspaceMember_AndNotToAnOutsider()
    {
        var owner = await _kit.NewUserAsync();
        var viewer = await _kit.NewUserAsync();
        var outsider = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (viewer, WorkspaceRole.Viewer));
        var project = await SeedProjectAsync(owner, shared);
        var imageId = await _kit.WithDbAsync(async db =>
        {
            var file = new PrintLogApi.Models.File { Path = $"{Guid.NewGuid()}.png", Size = 1, CreatedById = owner.Id, UpdatedById = owner.Id };
            var image = new ProjectImage { ProjectId = project, File = file, ContentType = "image/png", CreatedById = owner.Id, UpdatedById = owner.Id };
            db.Files.Add(file);
            db.ProjectImages.Add(image);
            await db.SaveChangesAsync(Ct);
            return image.Id;
        });

        using var scope = factory.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<PrintLogApi.Services.IProjectService>();

        Assert.NotNull(await projects.GetImageRefAsync(project, imageId, viewer.Id, thumbnail: false, Ct));
        Assert.Null(await projects.GetImageRefAsync(project, imageId, outsider.Id, thumbnail: false, Ct));
        Assert.Null(await projects.GetImageRefAsync(project, imageId, userId: null, thumbnail: false, Ct));
    }

    // ---- helpers ----

    private static AddPrintDTO NewPrint(long printerId) => new()
    {
        Title = "Workspace print",
        PrinterId = printerId,
        Status = Print.PrintStatus.Success,
        ViewStatus = Print.PrintViewStatus.Private,
        FilamentUsage = [],
    };

    private static PutProjectDto Rename(Guid id, string name) => new()
    {
        Id = id,
        Name = name,
        Status = Project.ProjectStatus.InProgress,
        ViewStatus = Project.ProjectViewStatus.Private,
    };

    private async Task<Guid> PostProjectAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Post, "/api/Projects", new AddProjectDto { Name = $"Project {Guid.NewGuid():N}" }, workspaceId);
        Assert.True(response.IsSuccessStatusCode, $"POST /api/Projects returned {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<ProjectDetailDto>(Ct))!.Id;
    }

    private Task<long?> WorkspaceOfAsync(Guid projectId) =>
        _kit.WithDbAsync(db => db.Projects.Where(p => p.Id == projectId).Select(p => p.WorkspaceId).SingleAsync(Ct));

    private Task<string> NameOfAsync(Guid projectId) =>
        _kit.WithDbAsync(db => db.Projects.Where(p => p.Id == projectId).Select(p => p.Name).SingleAsync(Ct));

    private async Task<List<Guid>> ListIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Projects?pageSize=100", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<ProjectSummaryDto>>(Ct);
        return page!.Items.Select(p => p.Id).ToList();
    }

    private async Task<List<Guid>> LookupIdsAsync(TestUser user, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Projects/lookup?PageNumber=1&PageSize=100", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<ProjectLookupDto>>(Ct);
        return page!.Items.Select(p => p.Id).ToList();
    }

    /// <summary>In id order: the seeded prints have no start date to sort by.</summary>
    private async Task<List<long>> ProjectPrintIdsAsync(TestUser user, Guid project, long? workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, $"/api/Projects/{project}/prints?PageSize=100", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<PagedList<PrintSummaryDTO>>(Ct);
        return page!.Items.Select(p => p.Id).Order().ToList();
    }

    private async Task<int> CommentCountAsync(TestUser user, long workspaceId)
    {
        var response = await _kit.SendAsync(user, HttpMethod.Get, "/api/Prints/summary?PageSize=100", workspaceId: workspaceId);
        response.EnsureSuccessStatusCode();
        return Assert.Single((await response.Content.ReadFromJsonAsync<PagedList<PrintSummaryDTO>>(Ct))!.Items).CommentCount;
    }

    private Task<long> SeedPrinterAsync(TestUser owner, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var printer = new Printer { Name = $"Seeded {Guid.NewGuid():N}", Make = "Bambu Lab", Model = "P1S", UserId = owner.Id, WorkspaceId = workspaceId, IsActive = true };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);
        return printer.Id;
    });

    private Task<Guid?> ProjectOfPrintAsync(long printId) =>
        _kit.WithDbAsync(db => db.Prints.Where(p => p.Id == printId).Select(p => p.ProjectId).SingleAsync(Ct));

    private Task<long> SeedPrintAsync(TestUser creator, long printerId, Guid? projectId = null) => _kit.WithDbAsync(async db =>
    {
        var print = new Print
        {
            Title = "Seeded print",
            PrinterId = printerId,
            ProjectId = projectId,
            Status = Print.PrintStatus.Success,
            ViewStatus = Print.PrintViewStatus.Private,
            CreatedById = creator.Id,
            UpdatedById = creator.Id,
        };
        db.Prints.Add(print);
        await db.SaveChangesAsync(Ct);
        return print.Id;
    });

    private Task<Guid> SeedProjectAsync(TestUser creator, long workspaceId) => _kit.WithDbAsync(async db =>
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Seeded {Guid.NewGuid():N}",
            Status = Project.ProjectStatus.InProgress,
            ViewStatus = Project.ProjectViewStatus.Private,
            CreatedById = creator.Id,
            UpdatedById = creator.Id,
            WorkspaceId = workspaceId,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync(Ct);
        return project.Id;
    });
}
