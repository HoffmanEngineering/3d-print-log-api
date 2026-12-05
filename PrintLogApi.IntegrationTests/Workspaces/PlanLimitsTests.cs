using PrintLogApi.IntegrationTests.Analytics;
using PrintLogApi.Models;
using PrintLogApi.Services.PlanLimits;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Spec section 8: a personal workspace has its owner's plan; a shared one is Pro while its
/// sponsor is Pro or its comp has not run out, else Free.
/// </summary>
public class PlanLimitsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly CustomWebApplicationFactory _factory = factory;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Personal_OwnerPro_IsPro()
    {
        var owner = await NewUserAsync(SubscriptionStatus.Active);

        Assert.Equal(PlanTier.Pro, await Limits().ForWorkspaceAsync(owner.PersonalWorkspaceId, Ct));
        Assert.Equal(PlanTier.Pro, await Limits().ForUserAsync(owner.Id, Ct));
    }

    [Fact]
    public async Task Personal_OwnerFree_IsFree()
    {
        var owner = await NewUserAsync(subscription: null);

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(owner.PersonalWorkspaceId, Ct));
        Assert.Equal(PlanTier.Free, await Limits().ForUserAsync(owner.Id, Ct));
    }

    [Fact]
    public async Task Personal_OwnerCanceled_IsFree()
    {
        var owner = await NewUserAsync(SubscriptionStatus.Canceled);

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(owner.PersonalWorkspaceId, Ct));
    }

    [Fact]
    public async Task Shared_SponsorPro_IsPro()
    {
        var sponsor = await NewUserAsync(SubscriptionStatus.Active);
        var workspace = await NewSharedAsync(sponsor.Id, compedUntil: null);

        Assert.Equal(PlanTier.Pro, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public async Task Shared_SponsorLapsed_IsFree()
    {
        var sponsor = await NewUserAsync(SubscriptionStatus.PastDue);
        var workspace = await NewSharedAsync(sponsor.Id, compedUntil: null);

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public async Task Shared_CompedInFuture_IsPro()
    {
        var workspace = await NewSharedAsync(sponsorId: null, compedUntil: Now.AddDays(30));

        Assert.Equal(PlanTier.Pro, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public async Task Shared_CompExpired_IsFree()
    {
        var workspace = await NewSharedAsync(sponsorId: null, compedUntil: Now.AddSeconds(-1));

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public async Task Shared_NoSponsorNoComp_IsFree()
    {
        var workspace = await NewSharedAsync(sponsorId: null, compedUntil: null);

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public async Task Shared_CreatorPro_ButNotSponsor_IsFree()
    {
        // Creating a shared workspace does not lend it the creator's plan; sponsoring does.
        var creator = await NewUserAsync(SubscriptionStatus.Active);
        var workspace = await NewSharedAsync(sponsorId: null, compedUntil: null, creatorId: creator.Id);

        Assert.Equal(PlanTier.Free, await Limits().ForWorkspaceAsync(workspace, Ct));
    }

    [Fact]
    public void Values_ComeFromSubscriptionLimits()
    {
        Assert.Equal(new PlanLimitValues(SubscriptionLimits.FreeMaxImages, SubscriptionLimits.FreeMaxFilesPerPrint, SubscriptionLimits.FreeMaxFileStorageBytes, SubscriptionLimits.FreeMaxWebhooks), PlanLimitValues.For(PlanTier.Free));
        Assert.Equal(new PlanLimitValues(SubscriptionLimits.ProMaxImages, SubscriptionLimits.ProMaxFilesPerPrint, SubscriptionLimits.ProMaxFileStorageBytes, SubscriptionLimits.ProMaxWebhooks), PlanLimitValues.For(PlanTier.Pro));
    }

    private IPlanLimits Limits()
    {
        var scope = _factory.Services.CreateScope();
        return new PlanLimits(scope.ServiceProvider.GetRequiredService<PrintLogContext>(), new SettableTimeProvider(Now));
    }

    private sealed record TestUser(long Id, long PersonalWorkspaceId);

    private async Task<TestUser> NewUserAsync(SubscriptionStatus? subscription)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-plan-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        var workspace = PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);
        if (subscription is { } status)
        {
            db.Subscriptions.Add(new Subscription { UserId = user.Id, Status = status, Plan = SubscriptionPlan.ProMonthly, CreatedById = user.Id, UpdatedById = user.Id });
            await db.SaveChangesAsync(Ct);
        }

        return new TestUser(user.Id, workspace.Id);
    }

    private async Task<long> NewSharedAsync(long? sponsorId, DateTimeOffset? compedUntil, long? creatorId = null)
    {
        var creator = creatorId ?? sponsorId ?? (await NewUserAsync(subscription: null)).Id;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var workspace = new Workspace
        {
            Kind = WorkspaceKind.Shared,
            Name = "Makerspace",
            CreatedById = creator,
            SponsorUserId = sponsorId,
            CompedUntil = compedUntil,
            CreatedDate = DateTime.UtcNow,
        };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }
}
