using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;

namespace TurfCoaching.Web.Infrastructure;

public static class DatabaseInitializer
{
    public const string DefaultAdminUserName = "admin";
    public const string DefaultAdminPassword = "Admin@123";

    /// <summary>
    /// Applies migrations (when enabled) and, only when the Users table is empty, creates the default Owner account
    /// admin / Admin@123. That password must be changed at first login.
    /// </summary>
    public static async Task InitialiseAsync(IServiceProvider services, IConfiguration config, ILogger log)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await using var db = await sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
        if (config.GetValue("Database:ApplyMigrationsOnStartup", false))
            await db.Database.MigrateAsync();

        if (await db.Users.AnyAsync()) return;
        db.CurrentUserName = "seed";
        var admin = new AppUser
        {
            UserName = DefaultAdminUserName, FullName = "Administrator", Role = Roles.Owner, IsActive = true, MustChangePassword = true
        };
        admin.PasswordHash = sp.GetRequiredService<IPasswordHasher<AppUser>>().HashPassword(admin, DefaultAdminPassword);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        log.LogWarning("Created default owner login '{User}' with password '{Password}'. It must be changed at first login.",
            DefaultAdminUserName, DefaultAdminPassword);
    }
}
