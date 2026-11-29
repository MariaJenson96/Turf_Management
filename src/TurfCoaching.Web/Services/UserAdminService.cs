using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Auth;

namespace TurfCoaching.Web.Services;

public record UserRow(int Id, string UserName, string? FullName, string Role, bool IsActive, bool LockedOut, bool MustChangePassword,
    DateTime? LastLoginUtc);

/// <summary>Owner-only management of the Users table (there is no public self-registration).</summary>
public class UserAdminService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, IPasswordHasher<AppUser> hasher, TimeProvider clock)
{
    public async Task<List<UserRow>> GetUsersAsync()
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        await using var db = await dbFactory.CreateAsync();
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.Users.AsNoTracking().OrderBy(u => u.UserName)
            .Select(u => new UserRow(u.Id, u.UserName, u.FullName, u.Role, u.IsActive, u.LockoutEndUtc != null && u.LockoutEndUtc > now,
                u.MustChangePassword, u.LastLoginUtc))
            .ToListAsync();
    }

    public async Task CreateAsync(string userName, string? fullName, string role, string password)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        userName = (userName ?? "").Trim();
        if (userName.Length < 3) throw new BusinessRuleException("User name must have at least 3 characters.");
        if (string.IsNullOrWhiteSpace(fullName)) throw new BusinessRuleException("Full name is required.");
        if (!Roles.All.Contains(role)) throw new BusinessRuleException("Select a valid role.");
        if (!PasswordPolicy.IsValid(password)) throw new BusinessRuleException("Password: " + PasswordPolicy.Description);
        await using var db = await dbFactory.CreateAsync();
        if (await db.Users.AnyAsync(u => u.UserName == userName)) throw new BusinessRuleException("That user name is already taken.");
        var user = new AppUser { UserName = userName, FullName = fullName?.Trim(), Role = role, IsActive = true, MustChangePassword = true };
        user.PasswordHash = hasher.HashPassword(user, password);
        db.Users.Add(user);
        await db.SaveChangesAsync();
    }

    public async Task SetRoleAsync(int userId, string role)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (!Roles.All.Contains(role)) throw new BusinessRuleException("Select a valid role.");
        await using var db = await dbFactory.CreateAsync();
        var user = await db.Users.FindAsync(userId) ?? throw new BusinessRuleException("User not found.");
        if (user.Role == Roles.Owner && role != Roles.Owner && await ActiveOwnersAsync(db) <= 1)
            throw new BusinessRuleException("At least one active Owner must remain.");
        user.Role = role;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // signs the user out everywhere
        await db.SaveChangesAsync();
    }

    public async Task SetActiveAsync(int userId, bool active)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        await using var db = await dbFactory.CreateAsync();
        var user = await db.Users.FindAsync(userId) ?? throw new BusinessRuleException("User not found.");
        if (!active && user.UserName == await currentUser.GetUserNameAsync()) throw new BusinessRuleException("You cannot deactivate your own account.");
        if (!active && user.Role == Roles.Owner && await ActiveOwnersAsync(db) <= 1)
            throw new BusinessRuleException("At least one active Owner must remain.");
        user.IsActive = active;
        user.LockoutEndUtc = null;
        user.FailedLoginCount = 0;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
    }

    /// <summary>Sets a temporary password; the user must change it at next login.</summary>
    public async Task ResetPasswordAsync(int userId, string newPassword)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (!PasswordPolicy.IsValid(newPassword)) throw new BusinessRuleException("Password: " + PasswordPolicy.Description);
        await using var db = await dbFactory.CreateAsync();
        var user = await db.Users.FindAsync(userId) ?? throw new BusinessRuleException("User not found.");
        user.PasswordHash = hasher.HashPassword(user, newPassword);
        user.MustChangePassword = true;
        user.LockoutEndUtc = null;
        user.FailedLoginCount = 0;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
    }

    private static Task<int> ActiveOwnersAsync(Data.ApplicationDbContext db) => db.Users.CountAsync(u => u.Role == Roles.Owner && u.IsActive);
}
