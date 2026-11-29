using System.ComponentModel.DataAnnotations;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Domain.Entities;

public class AttendanceSession : AuditableEntity
{
    public DateOnly SessionDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public int? ActivityId { get; set; }
    public Activity? Activity { get; set; }
    public int CoachId { get; set; }
    public Coach? Coach { get; set; }
    [StringLength(100)] public string? Name { get; set; }
    public SessionStatus Status { get; set; } = SessionStatus.Scheduled;
    public List<StudentAttendance> Attendance { get; set; } = [];
}

/// <summary>One record per student per session. A missing record means "Unmarked" — never treated as Absent.</summary>
public class StudentAttendance : AuditableEntity, IConcurrencyVersioned
{
    public int AttendanceSessionId { get; set; }
    public AttendanceSession? Session { get; set; }
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public AttendanceStatus Status { get; set; }
    public DateTime MarkedAtUtc { get; set; }
    [StringLength(256)] public string? MarkedBy { get; set; }
    [StringLength(300)] public string? Remarks { get; set; }
    public Guid Version { get; set; }
}

/// <summary>Effective-dated allocation percentages. Percentages are never shown in the allocation view.</summary>
public class RevenueAllocationRule : AuditableEntity
{
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    [Range(0, 100)] public decimal CoachPercentage { get; set; }
    [Range(0, 100)] public decimal AdminPercentage { get; set; }
    public AllocationBasis Basis { get; set; } = AllocationBasis.FeesCollected;
    [StringLength(300)] public string? Notes { get; set; }
}

/// <summary>
/// Accrued allocation for a single fee receipt. Stores the rule percentages used, so later rule edits never
/// change history. Business remainder is kept for reconciliation only and is not displayed.
/// </summary>
public class RevenueAllocationLine : AuditableEntity
{
    public int StudentFeePaymentId { get; set; }
    public StudentFeePayment? Payment { get; set; }
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public int? CoachId { get; set; }
    public Coach? Coach { get; set; }
    public int RevenueAllocationRuleId { get; set; }
    public RevenueAllocationRule? Rule { get; set; }
    public AllocationLineKind Kind { get; set; } = AllocationLineKind.Accrual;
    public DateOnly AccrualDate { get; set; }
    public decimal BaseAmount { get; set; }
    public decimal CoachPercentageApplied { get; set; }
    public decimal AdminPercentageApplied { get; set; }
    public decimal CoachAmount { get; set; }
    public decimal AdminAmount { get; set; }
    public decimal BusinessAmount { get; set; }
    /// <summary>Unsettled accrual voided because its receipt was reversed before settlement.</summary>
    public bool IsVoided { get; set; }
    public int? CoachSettlementId { get; set; }
    public Settlement? CoachSettlement { get; set; }
    public int? AdminSettlementId { get; set; }
    public Settlement? AdminSettlement { get; set; }
}

/// <summary>Coach settlement or admin allocation settlement. Draft → Approved → Paid; accrual ≠ payout.</summary>
public class Settlement : AuditableEntity, IConcurrencyVersioned
{
    [StringLength(30)] public string SettlementNumber { get; set; } = "";
    public PayeeType PayeeType { get; set; }
    public int? CoachId { get; set; }
    public Coach? Coach { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public decimal Amount { get; set; }
    public SettlementStatus Status { get; set; } = SettlementStatus.Draft;
    public DateTime? ApprovedAtUtc { get; set; }
    [StringLength(256)] public string? ApprovedBy { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    [StringLength(256)] public string? PaidBy { get; set; }
    public PaymentMethod? PayoutMethod { get; set; }
    [StringLength(100)] public string? PayoutReference { get; set; }
    public int? PayoutFinancialEntryId { get; set; }
    public FinancialEntry? PayoutFinancialEntry { get; set; }
    [StringLength(500)] public string? Remarks { get; set; }
    public Guid Version { get; set; }
}

/// <summary>Single-row configuration for absence notifications.</summary>
public class NotificationSetting
{
    public int Id { get; set; }
    public bool AutomationEnabled { get; set; }
    [Range(0, 1440)] public int SendDelayMinutes { get; set; } = 30;
    [Range(1, 10)] public int MaxAttempts { get; set; } = 5;
    [StringLength(10)] public string Language { get; set; } = "en";
    [Required, StringLength(200)] public string EmailSubjectTemplate { get; set; } = "";
    [Required, StringLength(2000)] public string EmailBodyTemplate { get; set; } = "";
    [StringLength(100)] public string WhatsAppTemplateName { get; set; } = "";
    [StringLength(10)] public string WhatsAppTemplateLanguage { get; set; } = "en";
}

public class NotificationLog
{
    public int Id { get; set; }
    public int StudentAttendanceId { get; set; }
    public StudentAttendance? StudentAttendance { get; set; }
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public NotificationChannel Channel { get; set; }
    /// <summary>Student or Guardian.</summary>
    public NotificationRecipient RecipientType { get; set; }
    [StringLength(200)] public string? Recipient { get; set; }
    public NotificationStatus Status { get; set; } = NotificationStatus.Pending;
    [StringLength(2000)] public string? Message { get; set; }
    public int AttemptCount { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ScheduledAtUtc { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    [StringLength(200)] public string? ProviderReference { get; set; }
    [StringLength(1000)] public string? LastError { get; set; }
}

public class AuditLog
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    [StringLength(256)] public string? UserName { get; set; }
    [Required, StringLength(100)] public string EntityName { get; set; } = "";
    [StringLength(50)] public string? EntityId { get; set; }
    [Required, StringLength(20)] public string Action { get; set; } = "";
    public string? Changes { get; set; }
}
