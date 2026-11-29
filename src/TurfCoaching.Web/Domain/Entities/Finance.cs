using System.ComponentModel.DataAnnotations;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Domain.Entities;

/// <summary>Header row of the main financial grid.</summary>
public class FinancialEntry : AuditableEntity, IConcurrencyVersioned
{
    public DateOnly EntryDate { get; set; }
    public int ActivityCategoryId { get; set; }
    public ActivityCategory? ActivityCategory { get; set; }
    public int? StudentId { get; set; }
    public Student? Student { get; set; }
    public TransactionType TransactionType { get; set; }
    public FinancialEntryKind Kind { get; set; } = FinancialEntryKind.Normal;
    public int? ReversesEntryId { get; set; }
    public FinancialEntry? ReversesEntry { get; set; }
    [StringLength(200)] public string? Description { get; set; }
    [StringLength(500)] public string? Remarks { get; set; }
    public bool IsDeleted { get; set; }
    public Guid Version { get; set; }

    /// <summary>The single source of money for this entry. Totals are computed from these rows only.</summary>
    public List<PaymentTransaction> Payments { get; set; } = [];
    /// <summary>Informational nested details; never summed into totals.</summary>
    public List<FinancialEntryDetail> Details { get; set; } = [];
}

public class FinancialEntryDetail
{
    public int Id { get; set; }
    public int FinancialEntryId { get; set; }
    public FinancialEntry? FinancialEntry { get; set; }
    public int? CategoryDetailFieldId { get; set; }
    public CategoryDetailField? CategoryDetailField { get; set; }
    [Required, StringLength(80)] public string Label { get; set; } = "";
    [StringLength(400)] public string? Value { get; set; }
}

/// <summary>Payment-method allocation (GP Pay / Cash) of a financial entry.</summary>
public class PaymentTransaction
{
    public int Id { get; set; }
    public int FinancialEntryId { get; set; }
    public FinancialEntry? FinancialEntry { get; set; }
    public PaymentMethod Method { get; set; }
    public TransactionType TransactionType { get; set; }
    /// <summary>Positive for normal entries; negative only on Reversal entries.</summary>
    public decimal Amount { get; set; }
    [StringLength(100)] public string? Reference { get; set; }
}

public class FeePlan : AuditableEntity
{
    [Required, StringLength(100)] public string Name { get; set; } = "";
    public int? ActivityId { get; set; }
    public Activity? Activity { get; set; }
    [Range(0, 99999999)] public decimal Amount { get; set; }
    public BillingFrequency Frequency { get; set; } = BillingFrequency.Monthly;
    /// <summary>Days after period start when the invoice becomes due.</summary>
    [Range(0, 90)] public int DueDays { get; set; } = 10;
    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>Fee obligation of a student for a billing period.</summary>
public class StudentFeeInvoice : AuditableEntity, IConcurrencyVersioned
{
    [StringLength(30)] public string InvoiceNumber { get; set; } = "";
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public int? FeePlanId { get; set; }
    public FeePlan? FeePlan { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public DateOnly DueDate { get; set; }
    public decimal Amount { get; set; }
    public bool IsCancelled { get; set; }
    [StringLength(500)] public string? Remarks { get; set; }
    public Guid Version { get; set; }
    public List<FeeAdjustment> Adjustments { get; set; } = [];
    public List<StudentFeePaymentAllocation> Allocations { get; set; } = [];
}

/// <summary>Explicit credit / discount / waiver that reduces the amount due on an invoice.</summary>
public class FeeAdjustment : AuditableEntity
{
    public int StudentFeeInvoiceId { get; set; }
    public StudentFeeInvoice? Invoice { get; set; }
    /// <summary>Positive reduces amount due; negative increases it (e.g. late fee).</summary>
    public decimal Amount { get; set; }
    [Required, StringLength(300)] public string Reason { get; set; } = "";
}

/// <summary>A receipt. Linked 1:1 to the FinancialEntry that carries its money, so it is never counted twice.</summary>
public class StudentFeePayment : AuditableEntity, IConcurrencyVersioned
{
    [StringLength(30)] public string ReceiptNumber { get; set; } = "";
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public DateOnly PaymentDate { get; set; }
    public decimal Amount { get; set; }
    public PaymentMethod Method { get; set; }
    [StringLength(100)] public string? TransactionReference { get; set; }
    [StringLength(500)] public string? Remarks { get; set; }
    public FeePaymentStatus Status { get; set; } = FeePaymentStatus.Posted;
    public DateTime? ReversedAtUtc { get; set; }
    [StringLength(256)] public string? ReversedBy { get; set; }
    [StringLength(300)] public string? ReversalReason { get; set; }
    public int FinancialEntryId { get; set; }
    public FinancialEntry? FinancialEntry { get; set; }
    public int? ReversalFinancialEntryId { get; set; }
    public FinancialEntry? ReversalFinancialEntry { get; set; }
    public Guid Version { get; set; }
    public List<StudentFeePaymentAllocation> Allocations { get; set; } = [];
}

public class StudentFeePaymentAllocation
{
    public int Id { get; set; }
    public int StudentFeePaymentId { get; set; }
    public StudentFeePayment? Payment { get; set; }
    public int StudentFeeInvoiceId { get; set; }
    public StudentFeeInvoice? Invoice { get; set; }
    public decimal Amount { get; set; }
}
