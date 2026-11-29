using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Auth;
using TurfCoaching.Web.Infrastructure.Notifications;
using TurfCoaching.Web.Services;

namespace TurfCoaching.Tests;

/// <summary>
/// Integration tests run the real services against SQL Server. Set TURF_TEST_SQL to a SQL Server connection string
/// (without Database=) – a uniquely named database is created, migrated and dropped per test run.
/// Tests are skipped when TURF_TEST_SQL is not set.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public static readonly string? BaseConnection = Environment.GetEnvironmentVariable("TURF_TEST_SQL");
    public string ConnectionString { get; private set; } = "";
    public const string TestJwtKey = "test-signing-key-that-is-long-enough-1234567890";
    public bool Available => !string.IsNullOrWhiteSpace(BaseConnection);

    public async Task InitializeAsync()
    {
        if (!Available) return;
        var b = new SqlConnectionStringBuilder(BaseConnection) { InitialCatalog = "TurfCoachingTests_" + Guid.NewGuid().ToString("N")[..8] };
        ConnectionString = b.ConnectionString;
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (!Available) return;
        await using var db = CreateContext();
        await db.Database.EnsureDeletedAsync();
    }

    public ApplicationDbContext CreateContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlServer(ConnectionString)
        .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
        .Options);

    /// <summary>Builds the application's services as a user with the given roles.</summary>
    public ServiceProvider Services(TestClock clock, params string[] roles)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(Policies.Register);
        services.AddDbContextFactory<ApplicationDbContext>(o => o.UseSqlServer(ConnectionString)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)));
        services.AddSingleton<AuthenticationStateProvider>(new FixedAuthState(roles));
        services.AddSingleton<TimeProvider>(clock);
        services.AddScoped<ICurrentUser, CurrentUser>();
        services.AddScoped<IAppDbContextFactory, AppDbContextFactory>();
        services.AddScoped<LookupService>();
        services.AddScoped<StudentService>();
        services.AddScoped<CoachService>();
        services.AddScoped<FinancialEntryService>();
        services.AddScoped<FeeService>();
        services.AddScoped<AllocationService>();
        services.AddScoped<AttendanceService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<ReportService>();
        services.AddScoped<BankReconciliationService>();
        services.AddScoped<UserAdminService>();
        services.Configure<JwtOptions>(o => o.Key = TestJwtKey);
        services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
        services.AddSingleton<JwtTokenService>();
        services.AddScoped<AuthService>();
        services.AddSingleton<FakeEmailProvider>();
        services.AddSingleton<IEmailProvider>(sp => sp.GetRequiredService<FakeEmailProvider>());
        services.AddSingleton<IWhatsAppProvider, FakeWhatsAppProvider>();
        services.AddScoped<NotificationProcessor>();
        return services.BuildServiceProvider();
    }
}

[CollectionDefinition(Name)]
public class SqlCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sql";
}

public sealed class FixedAuthState(string[] roles) : AuthenticationStateProvider
{
    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "tester@turf.local") };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))));
    }
}

public sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

public sealed class FakeEmailProvider : IEmailProvider
{
    public List<EmailMessage> Sent { get; } = [];
    public Queue<SendResult> NextResults { get; } = new();

    public Task<SendResult> SendAsync(EmailMessage message, CancellationToken ct)
    {
        var result = NextResults.Count > 0 ? NextResults.Dequeue() : SendResult.Ok("fake-" + (Sent.Count + 1));
        if (result.Success) Sent.Add(message);
        return Task.FromResult(result);
    }
}

public sealed class FakeWhatsAppProvider : IWhatsAppProvider
{
    public Task<SendResult> SendTemplateAsync(WhatsAppTemplateMessage message, CancellationToken ct) => Task.FromResult(SendResult.Ok("wa-1"));
}
