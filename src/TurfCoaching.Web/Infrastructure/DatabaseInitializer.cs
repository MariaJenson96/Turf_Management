using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;

namespace TurfCoaching.Web.Infrastructure;

public static class DatabaseInitializer
{
    /// <summary>
    /// Applies migrations (when enabled), creates roles and – only if there are no users – the first Owner account.
    /// The owner password comes from configuration (user-secrets / environment: SeedOwner__Password); if it is not
    /// supplied a random one is generated and written to the log once.
    /// </summary>
    public static async Task InitialiseAsync(IServiceProvider services, IConfiguration config, ILogger log)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        if (config.GetValue("Database:ApplyMigrationsOnStartup", false))
        {
            await using var db = await sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
            await db.Database.MigrateAsync();
        }

        var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in Roles.All)
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole(role));

        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        if (await users.Users.AnyAsync()) return;

        var email = config["SeedOwner:Email"];
        if (string.IsNullOrWhiteSpace(email))
        {
            log.LogWarning("No users exist and SeedOwner:Email is not configured – no owner account created.");
            return;
        }
        var password = config["SeedOwner:Password"];
        var generated = string.IsNullOrWhiteSpace(password);
        if (generated) password = "Tc!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).Replace('/', 'x').Replace('+', 'y') + "9a";

        var owner = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        var result = await users.CreateAsync(owner, password!);
        if (!result.Succeeded)
        {
            log.LogError("Owner account could not be created: {Errors}", string.Join(" ", result.Errors.Select(e => e.Description)));
            return;
        }
        await users.AddToRoleAsync(owner, Roles.Owner);
        if (generated)
            log.LogWarning("Created owner account {Email} with generated password: {Password}  (change it after first login)", email, password);
        else
            log.LogInformation("Created owner account {Email}", email);
    }
}
