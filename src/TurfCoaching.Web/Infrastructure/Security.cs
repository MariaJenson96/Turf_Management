using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;

namespace TurfCoaching.Web.Infrastructure;

public static class Roles
{
    public const string Owner = "Owner";
    public const string Admin = "Admin";
    public const string FrontDesk = "FrontDesk";
    public const string Coach = "Coach";
    public const string Finance = "Finance";
    public static readonly string[] All = [Owner, Admin, FrontDesk, Coach, Finance];
}

public static class Policies
{
    public const string FinanceView = nameof(FinanceView);
    public const string FinanceEdit = nameof(FinanceEdit);
    public const string StudentsView = nameof(StudentsView);
    public const string StudentsManage = nameof(StudentsManage);
    public const string CoachesManage = nameof(CoachesManage);
    public const string FeesRecord = nameof(FeesRecord);
    public const string AttendanceMark = nameof(AttendanceMark);
    public const string AllocationView = nameof(AllocationView);
    public const string PayoutApprove = nameof(PayoutApprove);
    public const string NotificationsManage = nameof(NotificationsManage);
    public const string SettingsManage = nameof(SettingsManage);

    public static void Register(AuthorizationOptions o)
    {
        // Every policy also requires that a forced password change has been completed.
        void Add(string name, params string[] roles) => o.AddPolicy(name, p => p.RequireAuthenticatedUser().RequireRole(roles)
            .RequireAssertion(ctx => !ctx.User.HasClaim(Auth.AuthClaims.MustChangePassword, "1")));
        Add(FinanceView, Roles.Owner, Roles.Admin, Roles.Finance, Roles.FrontDesk);
        Add(FinanceEdit, Roles.Owner, Roles.Admin, Roles.Finance);
        Add(StudentsView, Roles.All);
        Add(StudentsManage, Roles.Owner, Roles.Admin, Roles.FrontDesk);
        Add(CoachesManage, Roles.Owner, Roles.Admin);
        Add(FeesRecord, Roles.Owner, Roles.Admin, Roles.FrontDesk, Roles.Finance);
        Add(AttendanceMark, Roles.Owner, Roles.Admin, Roles.FrontDesk, Roles.Coach);
        // Salary, revenue allocation and payout details are restricted.
        Add(AllocationView, Roles.Owner, Roles.Admin, Roles.Finance);
        Add(PayoutApprove, Roles.Owner, Roles.Admin);
        Add(NotificationsManage, Roles.Owner, Roles.Admin);
        Add(SettingsManage, Roles.Owner);
    }
}

public interface ICurrentUser
{
    Task<string> GetUserNameAsync();
    /// <summary>Throws <see cref="UnauthorizedAccessException"/> when the user does not satisfy the policy.</summary>
    Task EnsureAsync(string policy);
    Task<bool> IsAuthorizedAsync(string policy);
}

public sealed class CurrentUser(AuthenticationStateProvider authState, IAuthorizationService authorization) : ICurrentUser
{
    private async Task<ClaimsPrincipal> PrincipalAsync()
    {
        try { return (await authState.GetAuthenticationStateAsync()).User; }
        catch (InvalidOperationException) { return new ClaimsPrincipal(new ClaimsIdentity()); }
    }

    public async Task<string> GetUserNameAsync()
    {
        var user = await PrincipalAsync();
        return user.Identity?.IsAuthenticated == true ? user.Identity.Name ?? "unknown" : "system";
    }

    public async Task<bool> IsAuthorizedAsync(string policy)
        => (await authorization.AuthorizeAsync(await PrincipalAsync(), policy)).Succeeded;

    public async Task EnsureAsync(string policy)
    {
        if (!await IsAuthorizedAsync(policy))
            throw new UnauthorizedAccessException("You are not authorised to perform this action.");
    }
}

/// <summary>Creates short-lived DbContexts (never one per circuit) stamped with the current user for audit.</summary>
public interface IAppDbContextFactory
{
    Task<ApplicationDbContext> CreateAsync();
}

public sealed class AppDbContextFactory(IDbContextFactory<ApplicationDbContext> factory, ICurrentUser currentUser) : IAppDbContextFactory
{
    public async Task<ApplicationDbContext> CreateAsync()
    {
        var db = await factory.CreateDbContextAsync();
        db.CurrentUserName = await currentUser.GetUserNameAsync();
        return db;
    }
}

/// <summary>Thrown for business-rule violations; the message is safe to show to users.</summary>
public sealed class BusinessRuleException(string message) : Exception(message);
