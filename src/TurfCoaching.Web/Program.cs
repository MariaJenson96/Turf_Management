using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TurfCoaching.Web.Components;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Auth;
using TurfCoaching.Web.Infrastructure.Notifications;
using TurfCoaching.Web.Services;

var builder = WebApplication.CreateBuilder(args);

CultureInfo.DefaultThreadCurrentCulture = Money.IndianCulture;
CultureInfo.DefaultThreadCurrentUICulture = Money.IndianCulture;

// Blazor Web App – Interactive Server only. No Web API controllers / Minimal APIs / internal HttpClient calls:
// components call the server-side C# services below directly, and services use EF Core.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Authentication: credentials are verified against the Users table; the app then issues a signed JWT
// (HMAC-SHA256) that the browser holds in an HttpOnly cookie. Every request validates the JWT and re-checks
// the user in the database; open Blazor circuits are re-validated every 5 minutes.
var jwt = builder.Configuration.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
var generatedDevKey = string.IsNullOrWhiteSpace(jwt.Key);
JwtOptions.EnsureKey(jwt, builder.Environment);
builder.Services.Configure<JwtOptions>(o =>
{
    builder.Configuration.GetSection(JwtOptions.Section).Bind(o);
    o.Key = jwt.Key;
});
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o => JwtSetup.Configure(o, jwt));
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, JwtRevalidatingAuthenticationStateProvider>();
builder.Services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddAuthorization(Policies.Register);

// Connection string stays server-side (appsettings / user-secrets / environment variables).
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
                       ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
// Short-lived contexts via factory: never one DbContext for a whole interactive circuit.
builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString)
        // Fee receipts / payouts reference entries that can never be soft-deleted (enforced in FinancialEntryService).
        .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// Application services
// Business clock: "today" follows App:TimeZone (default India Standard Time), whatever the server's time zone.
AppTime.Configure(builder.Configuration["App:TimeZone"]);
builder.Services.AddSingleton<TimeProvider, AppTimeProvider>();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<IAppDbContextFactory, AppDbContextFactory>();
builder.Services.AddScoped<LookupService>();
builder.Services.AddScoped<StudentService>();
builder.Services.AddScoped<CoachService>();
builder.Services.AddScoped<FinancialEntryService>();
builder.Services.AddScoped<FeeService>();
builder.Services.AddScoped<AllocationService>();
builder.Services.AddScoped<AttendanceService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<BankReconciliationService>();
builder.Services.AddScoped<UserAdminService>();

// Notifications: provider adapters + background worker
builder.Services.Configure<NotificationOptions>(builder.Configuration.GetSection(NotificationOptions.Section));
var notificationOptions = builder.Configuration.GetSection(NotificationOptions.Section).Get<NotificationOptions>() ?? new();
if (notificationOptions.EmailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<IEmailProvider, SmtpEmailProvider>();
else
    builder.Services.AddScoped<IEmailProvider, LogEmailProvider>();
if (notificationOptions.WhatsAppProvider.Equals("CloudApi", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddHttpClient<IWhatsAppProvider, WhatsAppCloudApiProvider>(c => c.Timeout = TimeSpan.FromSeconds(20));
else
    builder.Services.AddScoped<IWhatsAppProvider, LogWhatsAppProvider>();
builder.Services.AddScoped<NotificationProcessor>();
if (builder.Configuration.GetValue("Notifications:WorkerEnabled", true))
    builder.Services.AddHostedService<NotificationWorker>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
// Authentication must run before antiforgery validation: form tokens are bound to the signed-in user.
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (generatedDevKey)
    app.Logger.LogWarning("Jwt:Key is not configured – using a temporary development key. Sessions end when the app restarts.");

await DatabaseInitializer.InitialiseAsync(app.Services, app.Configuration, app.Logger);

app.Run();

public partial class Program;
