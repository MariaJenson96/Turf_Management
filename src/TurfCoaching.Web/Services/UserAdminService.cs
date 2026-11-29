using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public record UserRow(string Id, string Email, IReadOnlyList<string> Roles, bool LockedOut);

/// <summary>Owner-only user management (public self-registration is disabled).</summary>
public class UserAdminService(UserManager<ApplicationUser> users, ICurrentUser currentUser)
{
    public async Task<List<UserRow>> GetUsersAsync()
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        var list = await users.Users.OrderBy(u => u.Email).ToListAsync();
        var rows = new List<UserRow>();
        foreach (var u in list)
            rows.Add(new UserRow(u.Id, u.Email ?? u.UserName ?? "", (await users.GetRolesAsync(u)).ToList(),
                u.LockoutEnd is { } end && end > DateTimeOffset.UtcNow));
        return rows;
    }

    public async Task CreateAsync(string email, string password, IEnumerable<string> roles)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        var user = new ApplicationUser { UserName = email.Trim(), Email = email.Trim(), EmailConfirmed = true };
        Check(await users.CreateAsync(user, password));
        Check(await users.AddToRolesAsync(user, roles.Where(r => Roles.All.Contains(r))));
    }

    public async Task SetRolesAsync(string userId, IEnumerable<string> roles)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        var user = await users.FindByIdAsync(userId) ?? throw new BusinessRuleException("User not found.");
        var desired = roles.Where(r => Roles.All.Contains(r)).ToHashSet();
        var current = await users.GetRolesAsync(user);
        if (!desired.Contains(Roles.Owner) && current.Contains(Roles.Owner) && (await users.GetUsersInRoleAsync(Roles.Owner)).Count <= 1)
            throw new BusinessRuleException("At least one Owner must remain.");
        Check(await users.RemoveFromRolesAsync(user, current.Except(desired)));
        Check(await users.AddToRolesAsync(user, desired.Except(current)));
        await users.UpdateSecurityStampAsync(user);
    }

    public async Task SetLockedAsync(string userId, bool locked)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        var user = await users.FindByIdAsync(userId) ?? throw new BusinessRuleException("User not found.");
        if (locked && user.UserName == await currentUser.GetUserNameAsync()) throw new BusinessRuleException("You cannot lock your own account.");
        await users.SetLockoutEnabledAsync(user, true);
        Check(await users.SetLockoutEndDateAsync(user, locked ? DateTimeOffset.MaxValue : null));
        await users.UpdateSecurityStampAsync(user);
    }

    private static void Check(IdentityResult r)
    {
        if (!r.Succeeded) throw new BusinessRuleException(string.Join(" ", r.Errors.Select(e => e.Description)));
    }
}
