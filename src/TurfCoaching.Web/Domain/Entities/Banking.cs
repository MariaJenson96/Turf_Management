using System.ComponentModel.DataAnnotations;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Domain.Entities;

/// <summary>An uploaded bank e-statement. Only the parsed rows are kept; the PDF itself is not stored.</summary>
public class BankStatement : AuditableEntity
{
    [Required, StringLength(200)] public string FileName { get; set; } = "";
    /// <summary>SHA-256 of the uploaded file; the same file cannot be imported twice.</summary>
    [Required, StringLength(64)] public string FileSha256 { get; set; } = "";
    /// <summary>Account number with all but the last four digits masked.</summary>
    [StringLength(30)] public string? AccountMasked { get; set; }
    public DateOnly PeriodFrom { get; set; }
    public DateOnly PeriodTo { get; set; }
    public decimal? OpeningBalance { get; set; }
    public decimal? ClosingBalance { get; set; }
    public int TransactionCount { get; set; }
    public int DuplicateRowsSkipped { get; set; }
    public List<BankTransaction> Transactions { get; set; } = [];
}

public class BankTransaction : AuditableEntity
{
    public int BankStatementId { get; set; }
    public BankStatement? Statement { get; set; }
    public DateOnly TxnDate { get; set; }
    [Required, StringLength(300)] public string Particulars { get; set; } = "";
    [StringLength(40)] public string? Reference { get; set; }
    public BankChannel Channel { get; set; }
    public decimal Withdrawal { get; set; }
    public decimal Deposit { get; set; }
    public decimal? Balance { get; set; }
    /// <summary>Identity of the row across statements, so overlapping uploads are not double counted.</summary>
    [Required, StringLength(64)] public string RowHash { get; set; } = "";
    /// <summary>Excluded from the income comparison (e.g. the owner's own transfers, refunds).</summary>
    public bool IsExcluded { get; set; }
    [StringLength(200)] public string? ExcludedReason { get; set; }
}
