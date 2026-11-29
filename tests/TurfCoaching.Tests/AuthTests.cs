using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TurfCoaching.Web.Components.Account;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Auth;
using TurfCoaching.Web.Services;

namespace TurfCoaching.Tests;

public class AuthUnitTests
{
    private static readonly TestClock Clock = new(DateTimeOffset.UtcNow);
    private static JwtTokenService Tokens(string key = SqlServerFixture.TestJwtKey) => new(Options.Create(new JwtOptions { Key = key }), Clock);

    [Theory]
    [InlineData("Admin@123", true)]
    [InlineData("admin@123", false)]
    [InlineData("Admin123", false)]
    [InlineData("Ad@1", false)]
    public void Password_policy(string password, bool valid) => Assert.Equal(valid, PasswordPolicy.IsValid(password));

    [Fact]
    public void Token_carries_identity_role_and_stamp_and_validates()
    {
        var user = new AppUser { Id = 7, UserName = "desk", Role = Roles.FrontDesk, SecurityStamp = "abc", MustChangePassword = true };
        var (token, expires) = Tokens().CreateToken(user);
        Assert.Equal(Clock.Now.AddHours(8), expires);

        var principal = Tokens().Validate(token)!;
        Assert.Equal("desk", principal.Identity!.Name);
        Assert.True(principal.IsInRole(Roles.FrontDesk));
        Assert.Equal("7", principal.FindFirst(AuthClaims.UserId)!.Value);
        Assert.Equal("abc", principal.FindFirst(AuthClaims.Stamp)!.Value);
        Assert.True(principal.HasClaim(AuthClaims.MustChangePassword, "1"));
        Assert.Equal("HS256", new JwtSecurityTokenHandler().ReadJwtToken(token).Header.Alg);
    }

    [Fact]
    public void Token_signed_with_another_key_or_tampered_is_rejected()
    {
        var (token, _) = Tokens("another-signing-key-that-is-long-enough-000000").CreateToken(new AppUser { Id = 1, UserName = "x", Role = Roles.Owner });
        Assert.Null(Tokens().Validate(token));
        var (good, _) = Tokens().CreateToken(new AppUser { Id = 1, UserName = "x", Role = Roles.Coach });
        var parts = good.Split('.');
        var forgedPayload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(
            Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(parts[1]).Replace("\"Coach\"", "\"Owner\""));
        Assert.Null(Tokens().Validate($"{parts[0]}.{forgedPayload}.{parts[2]}"));
    }

    [Fact]
    public void Expired_token_is_rejected()
    {
        // Lifetime is checked against the real clock: a token issued 9 hours ago (8-hour expiry) must fail.
        var (old, _) = new JwtTokenService(Options.Create(new JwtOptions { Key = SqlServerFixture.TestJwtKey }),
            new TestClock(DateTimeOffset.UtcNow.AddHours(-9))).CreateToken(new AppUser { Id = 1, UserName = "x", Role = Roles.Owner });
        Assert.Null(Tokens().Validate(old));
    }

    [Theory]
    [InlineData("/fees", "/fees")]
    [InlineData("https://evil.example", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/Account/Logout", "/")]
    [InlineData(null, "/")]
    public void Return_url_must_be_local(string? url, string expected) => Assert.Equal(expected, Login.SafeReturnUrl(url));
}

[Collection(SqlCollection.Name)]
public class AuthIntegrationTests(SqlServerFixture fx)
{
    private readonly TestClock clock = new(DateTimeOffset.UtcNow);

    private async Task<(ServiceProvider Sp, string UserName)> CreateUserAsync(string role = Roles.FrontDesk, string password = "Start#Pass1")
    {
        var sp = fx.Services(clock, Roles.Owner);
        var name = "u" + Guid.NewGuid().ToString("N")[..8];
        await sp.GetRequiredService<UserAdminService>().CreateAsync(name, "Test User", role, password);
        return (sp, name);
    }

    [SkippableFact]
    public async Task Password_is_stored_hashed_and_login_verifies_against_users_table()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        var (sp, name) = await CreateUserAsync();
        await using var _ = sp;
        await using (var db = fx.CreateContext())
        {
            var row = await db.Users.SingleAsync(u => u.UserName == name);
            Assert.NotEqual("Start#Pass1", row.PasswordHash);
            Assert.DoesNotContain("Start#Pass1", row.PasswordHash);
            Assert.True(row.MustChangePassword);
            Assert.DoesNotContain(await db.AuditLogs.Where(a => a.EntityName == nameof(AppUser)).Select(a => a.Changes).ToListAsync(),
                c => c!.Contains(row.PasswordHash));
        }

        var auth = sp.GetRequiredService<AuthService>();
        Assert.Equal(LoginResult.InvalidCredentials, (await auth.LoginAsync(name, "Wrong#Pass1")).Result);
        Assert.Equal(LoginResult.InvalidCredentials, (await auth.LoginAsync("nobody-" + name, "Start#Pass1")).Result);
        var ok = await auth.LoginAsync(name, "Start#Pass1");
        Assert.Equal(LoginResult.Success, ok.Result);
        var principal = sp.GetRequiredService<JwtTokenService>().Validate(ok.Token!)!;
        Assert.True(principal.IsInRole(Roles.FrontDesk));
        await using var db2 = fx.CreateContext();
        Assert.True(await JwtSetup.UserStillValidAsync(db2, principal));
    }

    [SkippableFact]
    public async Task Repeated_failures_lock_the_account()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        var (sp, name) = await CreateUserAsync();
        await using var _ = sp;
        var auth = sp.GetRequiredService<AuthService>();
        for (var i = 0; i < 4; i++) Assert.Equal(LoginResult.InvalidCredentials, (await auth.LoginAsync(name, "bad")).Result);
        Assert.Equal(LoginResult.LockedOut, (await auth.LoginAsync(name, "bad")).Result);
        Assert.Equal(LoginResult.LockedOut, (await auth.LoginAsync(name, "Start#Pass1")).Result); // correct password refused while locked
        clock.Now = clock.Now.AddMinutes(16);
        Assert.Equal(LoginResult.Success, (await auth.LoginAsync(name, "Start#Pass1")).Result);
    }

    [SkippableFact]
    public async Task Changing_password_invalidates_old_tokens_and_clears_forced_change()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        var (sp, name) = await CreateUserAsync();
        await using var _ = sp;
        var auth = sp.GetRequiredService<AuthService>();
        var tokens = sp.GetRequiredService<JwtTokenService>();
        var first = await auth.LoginAsync(name, "Start#Pass1");
        var oldPrincipal = tokens.Validate(first.Token!)!;

        await Assert.ThrowsAsync<BusinessRuleException>(() => auth.ChangePasswordAsync(first.User!.Id, "Wrong#1x", "New#Pass22"));
        await Assert.ThrowsAsync<BusinessRuleException>(() => auth.ChangePasswordAsync(first.User!.Id, "Start#Pass1", "weak"));
        var (newToken, _) = await auth.ChangePasswordAsync(first.User!.Id, "Start#Pass1", "New#Pass22");

        await using var db = fx.CreateContext();
        Assert.False(await JwtSetup.UserStillValidAsync(db, oldPrincipal));
        var fresh = tokens.Validate(newToken)!;
        Assert.True(await JwtSetup.UserStillValidAsync(db, fresh));
        Assert.False(fresh.HasClaim(AuthClaims.MustChangePassword, "1"));
        Assert.Equal(LoginResult.InvalidCredentials, (await auth.LoginAsync(name, "Start#Pass1")).Result);
        Assert.Equal(LoginResult.Success, (await auth.LoginAsync(name, "New#Pass22")).Result);
    }

    [SkippableFact]
    public async Task Deactivation_and_role_change_end_existing_sessions()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        var (sp, name) = await CreateUserAsync();
        await using var _ = sp;
        var auth = sp.GetRequiredService<AuthService>();
        var admin = sp.GetRequiredService<UserAdminService>();
        var login = await auth.LoginAsync(name, "Start#Pass1");
        var principal = sp.GetRequiredService<JwtTokenService>().Validate(login.Token!)!;

        await admin.SetRoleAsync(login.User!.Id, Roles.Coach);
        await using (var db = fx.CreateContext()) Assert.False(await JwtSetup.UserStillValidAsync(db, principal));

        await admin.SetActiveAsync(login.User.Id, false);
        Assert.Equal(LoginResult.Inactive, (await auth.LoginAsync(name, "Start#Pass1")).Result);
        await admin.SetActiveAsync(login.User.Id, true);
        await admin.ResetPasswordAsync(login.User.Id, "Reset#Pass9");
        var after = await auth.LoginAsync(name, "Reset#Pass9");
        Assert.Equal(LoginResult.Success, after.Result);
        Assert.True(after.User!.MustChangePassword);
    }

    [SkippableFact]
    public async Task Forced_password_change_blocks_every_policy()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        var (sp, name) = await CreateUserAsync(Roles.Owner);
        await using var _ = sp;
        var login = await sp.GetRequiredService<AuthService>().LoginAsync(name, "Start#Pass1");
        var principal = sp.GetRequiredService<JwtTokenService>().Validate(login.Token!)!;
        var authz = sp.GetRequiredService<IAuthorizationService>();
        Assert.False((await authz.AuthorizeAsync(principal, Policies.StudentsView)).Succeeded);
    }

    [SkippableFact]
    public async Task Only_owners_manage_users_and_last_owner_is_protected()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var desk = fx.Services(clock, Roles.FrontDesk);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desk.GetRequiredService<UserAdminService>().GetUsersAsync());

        var (sp, name) = await CreateUserAsync();
        await using var _ = sp;
        var admin = sp.GetRequiredService<UserAdminService>();
        await Assert.ThrowsAsync<BusinessRuleException>(() => admin.CreateAsync(name, null, Roles.Coach, "Other#Pass1"));
        await Assert.ThrowsAsync<BusinessRuleException>(() => admin.CreateAsync("new" + name, null, Roles.Coach, "short"));

        // Demote every owner but one, then the last owner cannot be demoted.
        await using var db = fx.CreateContext();
        var owners = await db.Users.Where(u => u.Role == Roles.Owner && u.IsActive).ToListAsync();
        if (owners.Count == 0)
        {
            await admin.CreateAsync("own" + name, null, Roles.Owner, "Owner#Pass1");
            owners = await db.Users.Where(u => u.Role == Roles.Owner && u.IsActive).ToListAsync();
        }
        foreach (var o in owners.Skip(1)) await admin.SetActiveAsync(o.Id, false);
        await Assert.ThrowsAsync<BusinessRuleException>(() => admin.SetRoleAsync(owners[0].Id, Roles.Admin));
    }
}
