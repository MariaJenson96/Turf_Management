using System.ComponentModel.DataAnnotations;

namespace TurfCoaching.Web.Domain.Entities;

/// <summary>
/// Application login, stored in the Users table. Login is verified only against this table.
/// The password is never stored in plain text: <see cref="PasswordHash"/> holds a salted PBKDF2 hash.
/// </summary>
public class AppUser : AuditableEntity
{
    [Required, StringLength(100)] public string UserName { get; set; } = "";
    [StringLength(120)] public string? FullName { get; set; }
    [Required, StringLength(500)] public string PasswordHash { get; set; } = "";
    /// <summary>One of <c>Roles.All</c>.</summary>
    [Required, StringLength(30)] public string Role { get; set; } = "";
    public bool IsActive { get; set; } = true;
    /// <summary>Forces a password change at next login (set for the default admin and after a reset).</summary>
    public bool MustChangePassword { get; set; }
    public int FailedLoginCount { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public DateTime? LastLoginUtc { get; set; }
    /// <summary>Changes on password/role/status change; tokens carrying an old stamp are rejected.</summary>
    [Required, StringLength(64)] public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
}
