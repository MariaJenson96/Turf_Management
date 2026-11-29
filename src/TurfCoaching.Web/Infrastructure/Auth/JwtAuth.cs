using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;

namespace TurfCoaching.Web.Infrastructure.Auth;

public static class AuthClaims
{
    public const string UserId = "sub";
    public const string Name = "name";
    public const string Role = "role";
    public const string FullName = "full_name";
    public const string Stamp = "stamp";
    public const string MustChangePassword = "pwd_change";
    /// <summary>HttpOnly cookie that carries the JWT for the browser (Blazor Server has no client-side token storage).</summary>
    public const string CookieName = "turf_auth";
}

public class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "TurfCoaching";
    public string Audience { get; set; } = "TurfCoaching";
    /// <summary>HMAC-SHA256 signing key, at least 32 bytes. Supply via user-secrets / Jwt__Key. Never commit.</summary>
    public string? Key { get; set; }
    public int ExpiryHours { get; set; } = 8;
    public int MaxFailedAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;

    public SymmetricSecurityKey SigningKey() => new(Encoding.UTF8.GetBytes(Key!));

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = Issuer,
        ValidateAudience = true,
        ValidAudience = Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = SigningKey(),
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1),
        NameClaimType = AuthClaims.Name,
        RoleClaimType = AuthClaims.Role
    };

    /// <summary>Production must configure a key; Development falls back to a random per-process key (users re-login after restart).</summary>
    public static void EnsureKey(JwtOptions o, IHostEnvironment env, ILogger? log = null)
    {
        if (!string.IsNullOrWhiteSpace(o.Key) && Encoding.UTF8.GetByteCount(o.Key) >= 32) return;
        if (!env.IsDevelopment())
            throw new InvalidOperationException("Jwt:Key must be configured (at least 32 characters) via user-secrets or the Jwt__Key environment variable.");
        o.Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        log?.LogWarning("Jwt:Key is not configured – using a temporary development key. Sessions end when the app restarts.");
    }
}

public class JwtTokenService(IOptions<JwtOptions> options, TimeProvider clock)
{
    public (string Token, DateTimeOffset Expires) CreateToken(AppUser user)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        var expires = now.AddHours(o.ExpiryHours);
        var claims = new List<Claim>
        {
            new(AuthClaims.UserId, user.Id.ToString()),
            new(AuthClaims.Name, user.UserName),
            new(AuthClaims.Role, user.Role),
            new(AuthClaims.Stamp, user.SecurityStamp),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        if (!string.IsNullOrWhiteSpace(user.FullName)) claims.Add(new(AuthClaims.FullName, user.FullName));
        if (user.MustChangePassword) claims.Add(new(AuthClaims.MustChangePassword, "1"));

        var token = new JwtSecurityToken(o.Issuer, o.Audience, claims, now.UtcDateTime, expires.UtcDateTime,
            new SigningCredentials(o.SigningKey(), SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }

    public ClaimsPrincipal? Validate(string token)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            return handler.ValidateToken(token, options.Value.ValidationParameters(), out _);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException) { return null; }
    }
}

public enum LoginResult { Success, InvalidCredentials, LockedOut, Inactive }

public static class PasswordPolicy
{
    public const string Description = "At least 8 characters with an uppercase letter, a lowercase letter, a digit and a symbol.";

    public static bool IsValid(string? p) => p is { Length: >= 8 } && p.Any(char.IsUpper) && p.Any(char.IsLower)
                                            && p.Any(char.IsDigit) && p.Any(c => !char.IsLetterOrDigit(c));
}

/// <summary>Verifies credentials against the Users table only, with lockout after repeated failures.</summary>
public class AuthService(IDbContextFactory<ApplicationDbContext> dbFactory, IPasswordHasher<AppUser> hasher,
    JwtTokenService tokens, IOptions<JwtOptions> options, TimeProvider clock, ILogger<AuthService> log)
{
    public async Task<(LoginResult Result, AppUser? User, string? Token, DateTimeOffset Expires)> LoginAsync(string userName, string password)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var name = (userName ?? "").Trim();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == name);
        var now = clock.GetUtcNow().UtcDateTime;
        db.CurrentUserName = name;

        if (user is null)
        {
            // Spend the same effort as a real check so user names cannot be probed by timing.
            hasher.VerifyHashedPassword(new AppUser(), DummyHash, password ?? "");
            log.LogWarning("Failed login for unknown user {User}", name);
            return (LoginResult.InvalidCredentials, null, null, default);
        }
        if (!user.IsActive) return (LoginResult.Inactive, null, null, default);
        if (user.LockoutEndUtc is { } end && end > now) return (LoginResult.LockedOut, null, null, default);

        var verdict = hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? "");
        if (verdict == PasswordVerificationResult.Failed)
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= options.Value.MaxFailedAttempts)
            {
                user.LockoutEndUtc = now.AddMinutes(options.Value.LockoutMinutes);
                user.FailedLoginCount = 0;
            }
            await db.SaveChangesAsync();
            log.LogWarning("Failed login for {User}", name);
            return (user.LockoutEndUtc > now ? LoginResult.LockedOut : LoginResult.InvalidCredentials, null, null, default);
        }

        if (verdict == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = hasher.HashPassword(user, password!);
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        user.LastLoginUtc = now;
        await db.SaveChangesAsync();
        var (token, expires) = tokens.CreateToken(user);
        return (LoginResult.Success, user, token, expires);
    }

    /// <summary>Changes the user's own password and returns a fresh token (old tokens stop working).</summary>
    public async Task<(string Token, DateTimeOffset Expires)> ChangePasswordAsync(int userId, string currentPassword, string newPassword)
    {
        if (!PasswordPolicy.IsValid(newPassword)) throw new BusinessRuleException("New password: " + PasswordPolicy.Description);
        if (newPassword == currentPassword) throw new BusinessRuleException("The new password must be different from the current one.");
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.IsActive) ?? throw new BusinessRuleException("User not found.");
        db.CurrentUserName = user.UserName;
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword ?? "") == PasswordVerificationResult.Failed)
            throw new BusinessRuleException("The current password is incorrect.");
        user.PasswordHash = hasher.HashPassword(user, newPassword);
        user.MustChangePassword = false;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        return tokens.CreateToken(user);
    }

    private static readonly string DummyHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), Guid.NewGuid().ToString());

    public static void AppendCookie(HttpContext http, string token, DateTimeOffset expires) =>
        http.Response.Cookies.Append(AuthClaims.CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Expires = expires,
            IsEssential = true,
            Path = "/"
        });

    public static void DeleteCookie(HttpContext http) => http.Response.Cookies.Delete(AuthClaims.CookieName, new CookieOptions { Path = "/" });
}

/// <summary>
/// The JWT reaches the server in an HttpOnly cookie (or an Authorization: Bearer header). Unauthenticated page
/// requests are redirected to the login page instead of returning a bare 401.
/// </summary>
public static class JwtSetup
{
    public static void Configure(JwtBearerOptions o, JwtOptions jwt)
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = jwt.ValidationParameters();
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                if (string.IsNullOrEmpty(ctx.Token) && ctx.Request.Cookies.TryGetValue(AuthClaims.CookieName, out var cookie))
                    ctx.Token = cookie;
                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                // Reject tokens of deleted / deactivated users or whose password / role changed since issue.
                var db = await ctx.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
                await using (db)
                {
                    if (!await UserStillValidAsync(db, ctx.Principal!)) ctx.Fail("User is no longer valid.");
                }
            },
            OnChallenge = ctx =>
            {
                if (IsApiLike(ctx.Request)) return Task.CompletedTask;
                ctx.HandleResponse();
                if (ctx.AuthenticateFailure is not null) AuthService.DeleteCookie(ctx.HttpContext);
                var returnUrl = Uri.EscapeDataString(ctx.Request.PathBase + ctx.Request.Path + ctx.Request.QueryString);
                ctx.Response.Redirect($"{ctx.Request.PathBase}/Account/Login?ReturnUrl={returnUrl}");
                return Task.CompletedTask;
            },
            OnForbidden = ctx =>
            {
                if (!IsApiLike(ctx.Request))
                    ctx.Response.Redirect(ctx.HttpContext.User.HasClaim(AuthClaims.MustChangePassword, "1")
                        ? $"{ctx.Request.PathBase}/Account/ChangePassword"
                        : $"{ctx.Request.PathBase}/Account/AccessDenied");
                return Task.CompletedTask;
            }
        };
    }

    private static bool IsApiLike(HttpRequest r) => r.Path.StartsWithSegments("/_blazor") || r.Headers.Authorization.Count > 0;

    public static async Task<bool> UserStillValidAsync(ApplicationDbContext db, ClaimsPrincipal principal)
    {
        if (!int.TryParse(principal.FindFirst(AuthClaims.UserId)?.Value, out var id)) return false;
        var stamp = principal.FindFirst(AuthClaims.Stamp)?.Value;
        return await db.Users.AsNoTracking().AnyAsync(u => u.Id == id && u.IsActive && u.SecurityStamp == stamp);
    }
}

/// <summary>
/// Keeps long-lived Blazor circuits honest: every few minutes the user is re-checked against the Users table and
/// the token expiry, so a deactivated user, a role/password change or an expired token ends the session.
/// </summary>
public class JwtRevalidatingAuthenticationStateProvider(ILoggerFactory loggerFactory, IDbContextFactory<ApplicationDbContext> dbFactory,
    TimeProvider clock) : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(5);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
    {
        var user = state.User;
        if (user.Identity?.IsAuthenticated != true) return true;
        if (long.TryParse(user.FindFirst(JwtRegisteredClaimNames.Exp)?.Value, out var exp)
            && DateTimeOffset.FromUnixTimeSeconds(exp) <= clock.GetUtcNow()) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await JwtSetup.UserStillValidAsync(db, user);
    }
}
