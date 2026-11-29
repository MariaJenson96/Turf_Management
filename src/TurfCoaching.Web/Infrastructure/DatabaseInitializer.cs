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
    /// Runs at every start-up. Creates the database and its tables if they do not exist yet and applies any pending
    /// migrations (only the missing ones – existing data is kept). Then, only when the Users table is empty, creates
    /// the default Owner account admin / Admin@123, whose password must be changed at first login.
    /// Set Database:ApplyMigrationsOnStartup to false to manage the schema manually instead.
    /// </summary>
    public static async Task InitialiseAsync(IServiceProvider services, IConfiguration config, ILogger log)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await using var db = await sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();

        if (config.GetValue("Database:ApplyMigrationsOnStartup", true))
        {
            await WaitForSqlServerAsync(db, log);
            try
            {
                var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
                if (pending.Count == 0)
                    log.LogInformation("Database schema is up to date.");
                else
                {
                    log.LogInformation("Applying {Count} database migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
                    await db.Database.MigrateAsync(); // also creates the database when it does not exist
                    log.LogInformation("Database is ready.");
                }
            }
            catch (Exception ex)
            {
                log.LogCritical(ex, "The database could not be created or updated. Check the 'DefaultConnection' connection string, that SQL Server " +
                                    "is running, and that the login may create databases and tables (db_owner / dbcreator).");
                throw;
            }
        }
        else if ((await db.Database.GetPendingMigrationsAsync()).Any())
        {
            log.LogWarning("Database migrations are pending and automatic migration is off. Run 'dotnet ef database update' before using the app.");
        }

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

    /// <summary>
    /// After a server reboot the app can start before SQL Server accepts connections. Retry the connection
    /// (to the server, not the database, which may not exist yet) for about a minute before giving up.
    /// </summary>
    private static async Task WaitForSqlServerAsync(ApplicationDbContext db, ILogger log, int attempts = 12)
    {
        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.Database.GetConnectionString()) { InitialCatalog = "master", ConnectTimeout = 5 };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = new Microsoft.Data.SqlClient.SqlConnection(builder.ConnectionString);
                await connection.OpenAsync();
                return;
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (attempt < attempts && ex.Number is not (18456 or 4060))
            {
                // 18456 = login failed, 4060 = cannot open database: retrying will not help.
                log.LogWarning("SQL Server is not reachable yet (attempt {Attempt}/{Max}): {Message}", attempt, attempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
    }
}
