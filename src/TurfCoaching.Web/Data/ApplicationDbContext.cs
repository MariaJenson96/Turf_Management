using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using TurfCoaching.Web.Domain.Entities;

namespace TurfCoaching.Web.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    /// <summary>User name stamped on audit metadata. Set by <see cref="IAppDbContextFactory"/>.</summary>
    public string CurrentUserName { get; set; } = "system";

    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<ActivityCategory> ActivityCategories => Set<ActivityCategory>();
    public DbSet<CategoryDetailField> CategoryDetailFields => Set<CategoryDetailField>();
    public DbSet<Activity> Activities => Set<Activity>();
    public DbSet<Coach> Coaches => Set<Coach>();
    public DbSet<Student> Students => Set<Student>();
    public DbSet<StudentCoachAssignment> StudentCoachAssignments => Set<StudentCoachAssignment>();
    public DbSet<ContactConsent> ContactConsents => Set<ContactConsent>();
    public DbSet<FinancialEntry> FinancialEntries => Set<FinancialEntry>();
    public DbSet<FinancialEntryDetail> FinancialEntryDetails => Set<FinancialEntryDetail>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<FeePlan> FeePlans => Set<FeePlan>();
    public DbSet<StudentFeeInvoice> StudentFeeInvoices => Set<StudentFeeInvoice>();
    public DbSet<FeeAdjustment> FeeAdjustments => Set<FeeAdjustment>();
    public DbSet<StudentFeePayment> StudentFeePayments => Set<StudentFeePayment>();
    public DbSet<StudentFeePaymentAllocation> StudentFeePaymentAllocations => Set<StudentFeePaymentAllocation>();
    public DbSet<AttendanceSession> AttendanceSessions => Set<AttendanceSession>();
    public DbSet<StudentAttendance> StudentAttendances => Set<StudentAttendance>();
    public DbSet<RevenueAllocationRule> RevenueAllocationRules => Set<RevenueAllocationRule>();
    public DbSet<RevenueAllocationLine> RevenueAllocationLines => Set<RevenueAllocationLine>();
    public DbSet<Settlement> Settlements => Set<Settlement>();
    public DbSet<NotificationSetting> NotificationSettings => Set<NotificationSetting>();
    public DbSet<NotificationLog> NotificationLogs => Set<NotificationLog>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<BankStatement> BankStatements => Set<BankStatement>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        // Money columns: decimal(18,2) everywhere; percentages decimal(5,2).
        foreach (var property in builder.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
                     .Where(p => p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?)))
        {
            if (property.GetPrecision() is null)
                property.SetPrecision(18);
            if (property.GetScale() is null)
                property.SetScale(2);
        }

        // Explicit delete behaviour: restrict by default to preserve history.
        foreach (var fk in builder.Model.GetEntityTypes().SelectMany(t => t.GetForeignKeys())
                     .Where(fk => !fk.IsOwnership && fk.DeleteBehavior == DeleteBehavior.Cascade
                                  && ((IConventionForeignKey)fk).GetDeleteBehaviorConfigurationSource() != ConfigurationSource.Explicit
                                  && !fk.DeclaringEntityType.ClrType.Namespace!.StartsWith("Microsoft")))
        {
            fk.DeleteBehavior = DeleteBehavior.Restrict;
        }

        SeedData.Apply(builder);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
        => SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var pending = new List<(EntityEntry Entry, string Action, Dictionary<string, object?> Changes)>();

        foreach (var entry in ChangeTracker.Entries().ToList())
        {
            if (entry.State is EntityState.Detached or EntityState.Unchanged) continue;

            if (entry.Entity is IAuditable auditable)
            {
                if (entry.State == EntityState.Added)
                {
                    auditable.CreatedAtUtc = now;
                    auditable.CreatedBy = CurrentUserName;
                }
                else if (entry.State == EntityState.Modified)
                {
                    auditable.ModifiedAtUtc = now;
                    auditable.ModifiedBy = CurrentUserName;
                }
            }

            if (entry.Entity is IConcurrencyVersioned versioned && entry.State is EntityState.Added or EntityState.Modified)
                versioned.Version = Guid.NewGuid();

            if (IsAudited(entry))
                pending.Add((entry, entry.State.ToString(), CaptureChanges(entry)));
        }

        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        if (pending.Count > 0)
        {
            foreach (var (entry, action, changes) in pending)
            {
                var key = entry.Metadata.FindPrimaryKey()?.Properties
                    .Select(p => entry.Property(p.Name).CurrentValue?.ToString()).FirstOrDefault();
                AuditLogs.Add(new AuditLog
                {
                    TimestampUtc = now,
                    UserName = CurrentUserName,
                    EntityName = entry.Metadata.ClrType.Name,
                    EntityId = key,
                    Action = action,
                    Changes = JsonSerializer.Serialize(changes)
                });
            }
            await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        return result;
    }

    private static readonly HashSet<string> NotAudited =
    [
        nameof(AuditLog), nameof(NotificationLog)
    ];

    private static bool IsAudited(EntityEntry entry)
    {
        var type = entry.Metadata.ClrType;
        return type.Namespace == typeof(Student).Namespace && !NotAudited.Contains(type.Name);
    }

    private static readonly HashSet<string> MetadataProps =
    [
        nameof(IAuditable.CreatedAtUtc), nameof(IAuditable.CreatedBy), nameof(IAuditable.ModifiedAtUtc),
        nameof(IAuditable.ModifiedBy), nameof(IConcurrencyVersioned.Version)
    ];

    private static readonly HashSet<string> SecretProps = [nameof(AppUser.PasswordHash), nameof(AppUser.SecurityStamp)];

    private static Dictionary<string, object?> CaptureChanges(EntityEntry entry)
    {
        var changes = new Dictionary<string, object?>();
        foreach (var p in entry.Properties)
        {
            if (MetadataProps.Contains(p.Metadata.Name) || p.Metadata.IsPrimaryKey()) continue;
            if (SecretProps.Contains(p.Metadata.Name))
            {
                // Never write password hashes or security stamps into the audit log.
                if (entry.State != EntityState.Modified || p.IsModified && !Equals(p.OriginalValue, p.CurrentValue))
                    changes[p.Metadata.Name] = "***";
                continue;
            }
            switch (entry.State)
            {
                case EntityState.Added:
                    changes[p.Metadata.Name] = p.CurrentValue;
                    break;
                case EntityState.Deleted:
                    changes[p.Metadata.Name] = p.OriginalValue;
                    break;
                case EntityState.Modified when p.IsModified && !Equals(p.OriginalValue, p.CurrentValue):
                    changes[p.Metadata.Name] = new { From = p.OriginalValue, To = p.CurrentValue };
                    break;
            }
        }
        return changes;
    }
}
