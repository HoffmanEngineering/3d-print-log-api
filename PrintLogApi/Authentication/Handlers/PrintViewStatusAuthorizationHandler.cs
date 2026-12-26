using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Authentication.Handlers;

/// <summary>
/// A public or unlisted print is anyone's to read; a private one belongs to the members of its
/// printer's workspace. Scoped, because the membership check reads the caller's workspaces. The
/// resource must have its <see cref="Print.Printer"/> loaded.
/// </summary>
public class PrintViewStatusAuthorizationHandler(IWorkspaceCallers workspaceCallers) :
AuthorizationHandler<PublicOrCreatorRequirement, Print>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context,
                                                   PublicOrCreatorRequirement requirement,
                                                   Print resource)
    {
        if (resource?.ViewStatus == Print.PrintViewStatus.Public || resource?.ViewStatus == Print.PrintViewStatus.Unlisted)
        {
            context.Succeed(requirement);
        }
        else
        {
            // Both dereferences are null-forgiven rather than guarded so the generated IL is
            // unchanged: a null Identity or a missing NameIdentifier claim already threw here
            // before nullable analysis was turned on. Replacing either with a null check would
            // silently turn a 500 into an authorization denial. Tracked in #57.
            if (context.User.Identity!.IsAuthenticated)
            {
                var userId = long.Parse(context.User.FindFirst(ClaimTypes.NameIdentifier)!.Value);


                var caller = await workspaceCallers.ForUserAsync(userId, null, CancellationToken.None);
                if (caller.IsMember(resource?.Printer?.WorkspaceId))
                {
                    context.Succeed(requirement);
                }
            }

        }
    }
}

public class PublicOrCreatorRequirement : IAuthorizationRequirement { }

