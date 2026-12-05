using System.Globalization;
using Microsoft.ApplicationInsights;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;

namespace PrintLogApi.Users;

public class UserService(PrintLogContext context, TelemetryClient telemetry, TimeProvider timeProvider) : IUserService
{
    public User? GetLocalUserByAuthUserId(string authUserId)
    {
        return context.Users.Where(u => u.OAuthUserId == authUserId).FirstOrDefault();
    }

    public async Task<long> GetLocalUserIdByAuthUserId(string authUserId)
    {
        return await context.Users.Where(u => u.OAuthUserId == authUserId).Select(u => u.Id).FirstOrDefaultAsync();
    }

    /// <summary>
    /// Marks a user as in the process of deactivation.
    /// </summary>
    /// <param name="userId"></param>
    /// <returns></returns>
    public async Task MarkUserAsDeactivated(long userId)
    {
        var user = await context.Users.Where(u => u.Id == userId).SingleOrDefaultAsync();
        if (user is null)
        {
            throw new DoesNotExistException();
        }

        if (user.DeactivationDateTime.HasValue)
        {
            // If the user is already pending deactivation, don't modify the deactivation date.
            return;
        }

        user.DeactivationDateTime = DateTimeOffset.Now;

        context.Entry(user).State = EntityState.Modified;
        await context.SaveChangesAsync();
    }

    /// <summary>
    ///   Reactivates a user if they are in the process of deactivation, but not yet deleted.
    /// </summary>
    /// <param name="userId"></param>
    /// <returns></returns>
    public async Task ReactivateUser(long userId)
    {
        var user = await context.Users.Where(u => u.Id == userId).SingleOrDefaultAsync();
        if (user is null)
        {
            throw new DoesNotExistException();
        }

        user.DeactivationDateTime = null;

        context.Entry(user).State = EntityState.Modified;
        await context.SaveChangesAsync();
    }

    public async Task<User> CreateUserFromAuthId(string authUserId)
    {
        var newUser = new User
        {
            OAuthUserId = authUserId,
            ViewStatus = User.ProfileViewStatus.Public,
            CreatedDate = timeProvider.GetUtcNow(),
        };

        context.Users.Add(newUser);
        // In the same save, so no user ever exists without a personal workspace.
        Workspaces.PersonalWorkspaces.AddFor(context, newUser);

        try
        {
            await context.SaveChangesAsync();
            // Only on the insert that won. The constraint-violation branch below returns a
            // user a concurrent request already created — and already counted.
            var separator = authUserId.IndexOf('|', StringComparison.Ordinal);
            telemetry.TrackEvent("UserSignedUp", new Dictionary<string, string>
            {
                ["UserId"] = newUser.Id.ToString(CultureInfo.InvariantCulture),
                ["identityProvider"] = separator > 0 ? authUserId[..separator] : "unknown",
            });
        }
        catch (DbUpdateException dbUpdateEx)
        {
            // Check to see if there is a unique index exception thrown, 
            // due to a new user sending multiple HTTP requests at the same time and multiple local users trying to be created from the same auth id.
            if (dbUpdateEx.InnerException != null)
            {
                if (dbUpdateEx.InnerException is SqlException sqlException)
                {
                    switch (sqlException.Number)
                    {
                        case 2627:  // Unique constraint error
                        case 547:   // Constraint check violation
                        case 2601:  // Duplicated key row error
                                    // Constraint violation exception
                                    // A custom exception of yours for concurrency issues

                            // If we get a unique constraint error, then query for the user that was created.
                            // Null-forgiven: the unique-constraint violation means a
                            // concurrent insert won, so the row is there to read back.
                            return GetLocalUserByAuthUserId(authUserId)!;
                    }
                }
            }
        }

        return newUser;
    }
}
