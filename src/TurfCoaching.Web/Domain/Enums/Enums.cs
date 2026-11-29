namespace TurfCoaching.Web.Domain.Enums;

public enum Gender { NotSpecified = 0, Male = 1, Female = 2, Other = 3 }

public enum StudentStatus { Active = 1, Inactive = 2, OnHold = 3, Left = 4 }

public enum CoachStatus { Active = 1, Inactive = 2 }

public enum CompensationType { RevenueShare = 1, FixedSalary = 2, Hybrid = 3 }

/// <summary>Payment method used for a receipt or payout.</summary>
public enum PaymentMethod { GPPay = 1, Cash = 2 }

public enum TransactionType { Income = 1, Expense = 2 }

/// <summary>Normal entries are editable; reversal entries offset an earlier entry and are immutable.</summary>
public enum FinancialEntryKind { Normal = 1, Reversal = 2 }

public enum BillingFrequency { Monthly = 1, Quarterly = 2, HalfYearly = 3, Yearly = 4, OneTime = 5 }

public enum InvoiceStatus { Outstanding = 1, PartiallyPaid = 2, Paid = 3, Overdue = 4, Cancelled = 5 }

public enum FeePaymentStatus { Posted = 1, Reversed = 2 }

public enum SessionStatus { Scheduled = 1, Completed = 2, Cancelled = 3 }

public enum AttendanceStatus { Present = 1, Absent = 2, Late = 3, Excused = 4 }

public enum AllocationBasis { FeesCollected = 1 }

public enum AllocationLineKind { Accrual = 1, ReversalAdjustment = 2 }

public enum PayeeType { Coach = 1, Admin = 2 }

public enum SettlementStatus { Draft = 1, Approved = 2, Paid = 3, Cancelled = 4 }

public enum NotificationChannel { Email = 1, WhatsApp = 2 }

[Flags]
public enum ChannelPreference { None = 0, Email = 1, WhatsApp = 2, Both = Email | WhatsApp }

public enum NotificationRecipient { Student = 1, Guardian = 2, Both = 3 }

public enum NotificationStatus { Pending = 1, Sent = 2, Failed = 3, Suppressed = 4, Cancelled = 5 }

/// <summary>TimeRange values are stored as "HH:mm-HH:mm" (24-hour), e.g. "18:00-20:00".</summary>
public enum DetailFieldType { Text = 1, Number = 2, Date = 3, Time = 4, TimeRange = 5 }

/// <summary>How a bank statement line was made (from its particulars).</summary>
public enum BankChannel { Other = 0, Upi = 1, Cash = 2, Imps = 3, NeftRtgs = 4, Charges = 5 }

public enum ReconciliationGroup { Day = 1, Month = 2, Year = 3 }

/// <summary>Tally = app income equals included bank deposits; NoBankData = no uploaded statement covers the period.</summary>
public enum TallyStatus { Tally = 1, NotTally = 2, NoBankData = 3, PartialBankData = 4 }
