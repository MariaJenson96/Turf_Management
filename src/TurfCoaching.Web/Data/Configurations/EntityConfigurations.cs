using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TurfCoaching.Web.Domain.Entities;

namespace TurfCoaching.Web.Data.Configurations;

internal static class CodeColumn
{
    /// <summary>Database-generated human-readable code, e.g. STU00042 (persisted computed column).</summary>
    public static PropertyBuilder<string> AsGeneratedCode(this PropertyBuilder<string> p, string prefix)
        => p.HasMaxLength(20).HasComputedColumnSql($"'{prefix}' + RIGHT('00000' + CAST([Id] AS varchar(10)), 5)", stored: true);
}

public class AppUserConfig : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> b)
    {
        b.ToTable("Users");
        b.HasIndex(x => x.UserName).IsUnique();
    }
}

public class ActivityCategoryConfig : IEntityTypeConfiguration<ActivityCategory>
{
    public void Configure(EntityTypeBuilder<ActivityCategory> b)
    {
        b.HasIndex(x => x.Name).IsUnique();
        b.HasMany(x => x.DetailFields).WithOne(x => x.ActivityCategory)
            .HasForeignKey(x => x.ActivityCategoryId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class CategoryDetailFieldConfig : IEntityTypeConfiguration<CategoryDetailField>
{
    public void Configure(EntityTypeBuilder<CategoryDetailField> b)
        => b.HasIndex(x => new { x.ActivityCategoryId, x.FieldKey }).IsUnique();
}

public class ActivityConfig : IEntityTypeConfiguration<Activity>
{
    public void Configure(EntityTypeBuilder<Activity> b) => b.HasIndex(x => x.Name).IsUnique();
}

public class CoachConfig : IEntityTypeConfiguration<Coach>
{
    public void Configure(EntityTypeBuilder<Coach> b)
    {
        b.Property(x => x.CoachCode).AsGeneratedCode("CO");
        b.HasIndex(x => x.CoachCode).IsUnique();
        b.HasIndex(x => x.CoachName);
        b.HasIndex(x => x.MobileNumber);
        b.Property(x => x.RevenueSharePercentage).HasPrecision(5, 2);
        b.HasOne(x => x.SpecializationActivity).WithMany().HasForeignKey(x => x.SpecializationActivityId);
    }
}

public class StudentConfig : IEntityTypeConfiguration<Student>
{
    public void Configure(EntityTypeBuilder<Student> b)
    {
        b.Property(x => x.StudentCode).AsGeneratedCode("STU");
        b.HasIndex(x => x.StudentCode).IsUnique();
        b.HasIndex(x => x.StudentName);
        b.HasIndex(x => x.MobileNumber);
        b.HasIndex(x => new { x.Status, x.AssignedCoachId });
        b.HasOne(x => x.Activity).WithMany().HasForeignKey(x => x.ActivityId);
        b.HasOne(x => x.AssignedCoach).WithMany().HasForeignKey(x => x.AssignedCoachId);
        b.HasOne(x => x.FeePlan).WithMany().HasForeignKey(x => x.FeePlanId);
        b.HasMany(x => x.CoachAssignments).WithOne(x => x.Student).HasForeignKey(x => x.StudentId);
        b.HasMany(x => x.Consents).WithOne(x => x.Student).HasForeignKey(x => x.StudentId);
    }
}

public class StudentCoachAssignmentConfig : IEntityTypeConfiguration<StudentCoachAssignment>
{
    public void Configure(EntityTypeBuilder<StudentCoachAssignment> b)
    {
        b.HasOne(x => x.Coach).WithMany().HasForeignKey(x => x.CoachId);
        b.HasIndex(x => new { x.StudentId, x.EffectiveFrom });
    }
}

public class ContactConsentConfig : IEntityTypeConfiguration<ContactConsent>
{
    public void Configure(EntityTypeBuilder<ContactConsent> b)
        => b.HasIndex(x => new { x.StudentId, x.Channel, x.ContactValue }).IsUnique();
}

public class FinancialEntryConfig : IEntityTypeConfiguration<FinancialEntry>
{
    public void Configure(EntityTypeBuilder<FinancialEntry> b)
    {
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasIndex(x => x.EntryDate);
        b.HasIndex(x => new { x.ActivityCategoryId, x.EntryDate });
        b.HasOne(x => x.ActivityCategory).WithMany().HasForeignKey(x => x.ActivityCategoryId);
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        b.HasOne(x => x.ReversesEntry).WithMany().HasForeignKey(x => x.ReversesEntryId);
        b.HasIndex(x => x.ReversesEntryId).IsUnique().HasFilter("[ReversesEntryId] IS NOT NULL");
        b.HasMany(x => x.Payments).WithOne(x => x.FinancialEntry).HasForeignKey(x => x.FinancialEntryId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasMany(x => x.Details).WithOne(x => x.FinancialEntry).HasForeignKey(x => x.FinancialEntryId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasQueryFilter(x => !x.IsDeleted);
    }
}

public class PaymentTransactionConfig : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> b)
    {
        b.HasIndex(x => new { x.FinancialEntryId, x.Method }).IsUnique();
        b.HasQueryFilter(x => !x.FinancialEntry!.IsDeleted);
    }
}

public class FinancialEntryDetailConfig : IEntityTypeConfiguration<FinancialEntryDetail>
{
    public void Configure(EntityTypeBuilder<FinancialEntryDetail> b)
    {
        b.HasOne(x => x.CategoryDetailField).WithMany().HasForeignKey(x => x.CategoryDetailFieldId);
        b.HasQueryFilter(x => !x.FinancialEntry!.IsDeleted);
    }
}

public class FeePlanConfig : IEntityTypeConfiguration<FeePlan>
{
    public void Configure(EntityTypeBuilder<FeePlan> b)
    {
        b.HasIndex(x => x.Name).IsUnique();
        b.HasOne(x => x.Activity).WithMany().HasForeignKey(x => x.ActivityId);
    }
}

public class StudentFeeInvoiceConfig : IEntityTypeConfiguration<StudentFeeInvoice>
{
    public void Configure(EntityTypeBuilder<StudentFeeInvoice> b)
    {
        b.Property(x => x.InvoiceNumber).AsGeneratedCode("INV");
        b.HasIndex(x => x.InvoiceNumber).IsUnique();
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        b.HasOne(x => x.FeePlan).WithMany().HasForeignKey(x => x.FeePlanId);
        // One active invoice per student and billing period.
        b.HasIndex(x => new { x.StudentId, x.PeriodStart }).IsUnique().HasFilter("[IsCancelled] = 0");
        b.HasIndex(x => x.DueDate);
        b.HasMany(x => x.Adjustments).WithOne(x => x.Invoice).HasForeignKey(x => x.StudentFeeInvoiceId);
        b.HasMany(x => x.Allocations).WithOne(x => x.Invoice).HasForeignKey(x => x.StudentFeeInvoiceId);
    }
}

public class StudentFeePaymentConfig : IEntityTypeConfiguration<StudentFeePayment>
{
    public void Configure(EntityTypeBuilder<StudentFeePayment> b)
    {
        b.Property(x => x.ReceiptNumber).AsGeneratedCode("RCP");
        b.HasIndex(x => x.ReceiptNumber).IsUnique();
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        b.HasIndex(x => new { x.StudentId, x.PaymentDate });
        // Duplicate-posting guard: a transaction reference can be used once per payment method.
        b.HasIndex(x => new { x.Method, x.TransactionReference }).IsUnique()
            .HasFilter("[TransactionReference] IS NOT NULL");
        // The same receipt can never be linked to two financial entries.
        b.HasOne(x => x.FinancialEntry).WithMany().HasForeignKey(x => x.FinancialEntryId);
        b.HasIndex(x => x.FinancialEntryId).IsUnique();
        b.HasOne(x => x.ReversalFinancialEntry).WithMany().HasForeignKey(x => x.ReversalFinancialEntryId);
        b.HasMany(x => x.Allocations).WithOne(x => x.Payment).HasForeignKey(x => x.StudentFeePaymentId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class StudentFeePaymentAllocationConfig : IEntityTypeConfiguration<StudentFeePaymentAllocation>
{
    public void Configure(EntityTypeBuilder<StudentFeePaymentAllocation> b)
        => b.HasIndex(x => new { x.StudentFeePaymentId, x.StudentFeeInvoiceId }).IsUnique();
}

public class AttendanceSessionConfig : IEntityTypeConfiguration<AttendanceSession>
{
    public void Configure(EntityTypeBuilder<AttendanceSession> b)
    {
        b.HasOne(x => x.Coach).WithMany().HasForeignKey(x => x.CoachId);
        b.HasOne(x => x.Activity).WithMany().HasForeignKey(x => x.ActivityId);
        b.HasIndex(x => new { x.SessionDate, x.CoachId, x.StartTime }).IsUnique();
        b.HasMany(x => x.Attendance).WithOne(x => x.Session).HasForeignKey(x => x.AttendanceSessionId);
    }
}

public class StudentAttendanceConfig : IEntityTypeConfiguration<StudentAttendance>
{
    public void Configure(EntityTypeBuilder<StudentAttendance> b)
    {
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        // Duplicate prevention: one record per student per session.
        b.HasIndex(x => new { x.AttendanceSessionId, x.StudentId }).IsUnique();
    }
}

public class RevenueAllocationRuleConfig : IEntityTypeConfiguration<RevenueAllocationRule>
{
    public void Configure(EntityTypeBuilder<RevenueAllocationRule> b)
    {
        b.Property(x => x.CoachPercentage).HasPrecision(5, 2);
        b.Property(x => x.AdminPercentage).HasPrecision(5, 2);
        b.HasIndex(x => x.EffectiveFrom).IsUnique();
    }
}

public class RevenueAllocationLineConfig : IEntityTypeConfiguration<RevenueAllocationLine>
{
    public void Configure(EntityTypeBuilder<RevenueAllocationLine> b)
    {
        b.Property(x => x.CoachPercentageApplied).HasPrecision(5, 2);
        b.Property(x => x.AdminPercentageApplied).HasPrecision(5, 2);
        b.HasOne(x => x.Payment).WithMany().HasForeignKey(x => x.StudentFeePaymentId);
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        b.HasOne(x => x.Coach).WithMany().HasForeignKey(x => x.CoachId);
        b.HasOne(x => x.Rule).WithMany().HasForeignKey(x => x.RevenueAllocationRuleId);
        b.HasOne(x => x.CoachSettlement).WithMany().HasForeignKey(x => x.CoachSettlementId);
        b.HasOne(x => x.AdminSettlement).WithMany().HasForeignKey(x => x.AdminSettlementId);
        b.HasIndex(x => new { x.StudentFeePaymentId, x.Kind }).IsUnique();
        b.HasIndex(x => new { x.CoachId, x.AccrualDate });
    }
}

public class SettlementConfig : IEntityTypeConfiguration<Settlement>
{
    public void Configure(EntityTypeBuilder<Settlement> b)
    {
        b.Property(x => x.SettlementNumber).AsGeneratedCode("SET");
        b.HasIndex(x => x.SettlementNumber).IsUnique();
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne(x => x.Coach).WithMany().HasForeignKey(x => x.CoachId);
        b.HasOne(x => x.PayoutFinancialEntry).WithMany().HasForeignKey(x => x.PayoutFinancialEntryId);
        b.HasIndex(x => new { x.PayeeType, x.CoachId, x.PeriodStart });
    }
}

public class NotificationLogConfig : IEntityTypeConfiguration<NotificationLog>
{
    public void Configure(EntityTypeBuilder<NotificationLog> b)
    {
        b.HasOne(x => x.StudentAttendance).WithMany().HasForeignKey(x => x.StudentAttendanceId);
        b.HasOne(x => x.Student).WithMany().HasForeignKey(x => x.StudentId);
        // No duplicate messages for the same absence event / channel / recipient.
        b.HasIndex(x => new { x.StudentAttendanceId, x.Channel, x.RecipientType }).IsUnique();
        b.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
    }
}

public class BankStatementConfig : IEntityTypeConfiguration<BankStatement>
{
    public void Configure(EntityTypeBuilder<BankStatement> b)
    {
        b.HasIndex(x => x.FileSha256).IsUnique();
        b.HasIndex(x => new { x.PeriodFrom, x.PeriodTo });
        // Deleting a statement removes the rows it imported.
        b.HasMany(x => x.Transactions).WithOne(x => x.Statement).HasForeignKey(x => x.BankStatementId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class BankTransactionConfig : IEntityTypeConfiguration<BankTransaction>
{
    public void Configure(EntityTypeBuilder<BankTransaction> b)
    {
        b.HasIndex(x => x.RowHash).IsUnique();
        b.HasIndex(x => x.TxnDate);
    }
}

public class AuditLogConfig : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> b)
    {
        b.HasIndex(x => new { x.EntityName, x.EntityId });
        b.HasIndex(x => x.TimestampUtc);
    }
}
