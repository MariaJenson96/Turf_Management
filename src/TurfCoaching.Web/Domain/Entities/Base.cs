namespace TurfCoaching.Web.Domain.Entities;

/// <summary>Created/modified metadata, set automatically by <c>ApplicationDbContext.SaveChangesAsync</c>.</summary>
public interface IAuditable
{
    DateTime CreatedAtUtc { get; set; }
    string? CreatedBy { get; set; }
    DateTime? ModifiedAtUtc { get; set; }
    string? ModifiedBy { get; set; }
}

/// <summary>Optimistic concurrency token. Regenerated on every update (provider independent).</summary>
public interface IConcurrencyVersioned
{
    Guid Version { get; set; }
}

public abstract class AuditableEntity : IAuditable
{
    public int Id { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedAtUtc { get; set; }
    public string? ModifiedBy { get; set; }
}
