using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public class FeeFilter
{
    public string? Search { get; set; }
    public int? CoachId { get; set; }
    public int? ActivityId { get; set; }
    public InvoiceStatus? Status { get; set; }
    public bool IncludeInactive { get; set; }
}

public record StudentFeeRow(
    int StudentId, string StudentCode, string StudentName, string MobileNumber, string? CoachName, string? Activity,
    decimal FeeAmount, decimal FeeDue, decimal AmountPaid, decimal Credit, decimal BalanceDue, DateOnly? LastPaymentDate,
    InvoiceStatus? PaymentStatus);

public record InvoiceRow(int Id, string InvoiceNumber, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly DueDate,
    decimal Amount, decimal Adjustments, decimal Paid, decimal Balance, InvoiceStatus Status, string? Remarks);

public record PaymentRow(int Id, string ReceiptNumber, int StudentId, string StudentName, DateOnly PaymentDate, decimal Amount,
    PaymentMethod Method, string? Reference, FeePaymentStatus Status, string? Remarks, string? ReversalReason,
    string? CreatedBy, Guid Version, string AppliedTo);

public class FeePaymentInput
{
    public int StudentId { get; set; }
    public DateOnly PaymentDate { get; set; }
    public decimal Amount { get; set; }
    public PaymentMethod Method { get; set; } = PaymentMethod.Cash;
    public string? TransactionReference { get; set; }
    public string? Remarks { get; set; }
    public string? Description { get; set; }
    /// <summary>Set after the user confirms a suspected duplicate (same student, date, amount, method).</summary>
    public bool ConfirmPossibleDuplicate { get; set; }
    /// <summary>
    /// Student Fees form: reference and remarks are mandatory. Receipts posted from the Dashboard row
    /// (which has no reference / remarks fields) leave this off.
    /// </summary>
    public bool RequireAllFields { get; set; }
    public List<DetailValue> Details { get; set; } = [];
}

public class PossibleDuplicatePaymentException(string message) : Exception(message);

public class FeeService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, AllocationService allocation, TimeProvider clock)
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public async Task<List<StudentFeeRow>> GetOverviewAsync(FeeFilter f)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var students = db.Students.AsNoTracking().AsQueryable();
        if (!f.IncludeInactive) students = students.Where(s => s.Status == StudentStatus.Active || s.Status == StudentStatus.OnHold);
        if (!string.IsNullOrWhiteSpace(f.Search))
            students = students.Where(s => s.StudentName.Contains(f.Search) || s.MobileNumber.Contains(f.Search) || s.StudentCode.Contains(f.Search));
        if (f.CoachId is { } c) students = students.Where(s => s.AssignedCoachId == c);
        if (f.ActivityId is { } a) students = students.Where(s => s.ActivityId == a);

        var list = await students.OrderBy(s => s.StudentName).Select(s => new
        {
            s.Id, s.StudentCode, s.StudentName, s.MobileNumber, Coach = s.AssignedCoach!.CoachName, Activity = s.Activity!.Name,
            Fee = s.FeeAmountOverride ?? (s.FeePlan != null ? s.FeePlan.Amount : 0m)
        }).ToListAsync();
        var ids = list.Select(s => s.Id).ToList();
        var invoices = await InvoiceRowsAsync(db, db.StudentFeeInvoices.Where(i => ids.Contains(i.StudentId)));
        var payments = await db.StudentFeePayments.Where(p => ids.Contains(p.StudentId) && p.Status == FeePaymentStatus.Posted)
            .GroupBy(p => p.StudentId)
            .Select(g => new { g.Key, Total = g.Sum(p => p.Amount), Last = g.Max(p => p.PaymentDate) })
            .ToDictionaryAsync(x => x.Key);

        var rows = list.Select(s =>
        {
            var inv = invoices.Where(i => i.StudentId == s.Id && i.Row.Status != InvoiceStatus.Cancelled).Select(i => i.Row).ToList();
            var due = inv.Sum(i => i.Amount - i.Adjustments);
            var allocated = inv.Sum(i => i.Paid);
            var pay = payments.GetValueOrDefault(s.Id);
            var totalPaid = pay?.Total ?? 0m;
            InvoiceStatus? status = inv.Count == 0 ? null
                : inv.Any(i => i.Status == InvoiceStatus.Overdue) ? InvoiceStatus.Overdue
                : inv.All(i => i.Status == InvoiceStatus.Paid) ? InvoiceStatus.Paid
                : inv.Any(i => i.Status is InvoiceStatus.PartiallyPaid or InvoiceStatus.Paid) ? InvoiceStatus.PartiallyPaid
                : InvoiceStatus.Outstanding;
            return new StudentFeeRow(s.Id, s.StudentCode, s.StudentName, s.MobileNumber, s.Coach, s.Activity, s.Fee, due,
                totalPaid, totalPaid - allocated, due - allocated, pay?.Last, status);
        });
        if (f.Status is { } st) rows = rows.Where(r => r.PaymentStatus == st);
        return rows.ToList();
    }

    private async Task<List<(int StudentId, InvoiceRow Row)>> InvoiceRowsAsync(ApplicationDbContext db, IQueryable<StudentFeeInvoice> q)
    {
        var data = await q.AsNoTracking().OrderBy(i => i.PeriodStart).Select(i => new
        {
            i.Id, i.StudentId, i.InvoiceNumber, i.PeriodStart, i.PeriodEnd, i.DueDate, i.Amount, i.IsCancelled, i.Remarks,
            Adjustments = i.Adjustments.Sum(a => (decimal?)a.Amount) ?? 0m,
            Paid = i.Allocations.Where(a => a.Payment!.Status == FeePaymentStatus.Posted).Sum(a => (decimal?)a.Amount) ?? 0m
        }).ToListAsync();
        return data.Select(i => (i.StudentId, new InvoiceRow(i.Id, i.InvoiceNumber, i.PeriodStart, i.PeriodEnd, i.DueDate, i.Amount,
            i.Adjustments, i.Paid, FeeRules.BalanceDue(i.Amount, i.Adjustments, i.Paid),
            FeeRules.Status(i.Amount, i.Adjustments, i.Paid, i.DueDate, Today, i.IsCancelled), i.Remarks))).ToList();
    }

    public async Task<List<InvoiceRow>> GetInvoicesAsync(int studentId)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        return (await InvoiceRowsAsync(db, db.StudentFeeInvoices.Where(i => i.StudentId == studentId))).Select(x => x.Row).ToList();
    }

    public async Task<List<PaymentRow>> GetPaymentsAsync(int? studentId, DateOnly? from, DateOnly? to, PaymentMethod? method = null)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.StudentFeePayments.AsNoTracking().AsQueryable();
        if (studentId is { } s) q = q.Where(p => p.StudentId == s);
        if (from is { } f) q = q.Where(p => p.PaymentDate >= f);
        if (to is { } t) q = q.Where(p => p.PaymentDate <= t);
        if (method is { } m) q = q.Where(p => p.Method == m);
        var rows = await q.OrderByDescending(p => p.PaymentDate).ThenByDescending(p => p.Id).Select(p => new
        {
            p.Id, p.ReceiptNumber, p.StudentId, p.Student!.StudentName, p.PaymentDate, p.Amount, p.Method, p.TransactionReference,
            p.Status, p.Remarks, p.ReversalReason, p.CreatedBy, p.Version,
            Applied = p.Allocations.Select(a => a.Invoice!.InvoiceNumber + " " + a.Amount).ToList()
        }).ToListAsync();
        return rows.Select(p => new PaymentRow(p.Id, p.ReceiptNumber, p.StudentId, p.StudentName, p.PaymentDate, p.Amount, p.Method,
            p.TransactionReference, p.Status, p.Remarks, p.ReversalReason, p.CreatedBy, p.Version,
            p.Applied.Count == 0 ? "Credit" : string.Join(", ", p.Applied))).ToList();
    }

    /// <summary>Generates invoices for the billing period containing <paramref name="periodDate"/> for all active students with a fee plan.</summary>
    public async Task<int> GenerateInvoicesAsync(DateOnly periodDate)
    {
        await currentUser.EnsureAsync(Policies.FeesRecord);
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var students = await db.Students.Include(s => s.FeePlan)
            .Where(s => s.Status == StudentStatus.Active && s.FeePlanId != null && s.FeePlan!.IsActive)
            .ToListAsync();
        var created = new List<StudentFeeInvoice>();
        foreach (var s in students)
        {
            var plan = s.FeePlan!;
            var (start, end) = FeeRules.Period(plan.Frequency, periodDate);
            if (plan.Frequency == BillingFrequency.OneTime)
            {
                if (await db.StudentFeeInvoices.AnyAsync(i => i.StudentId == s.Id && i.FeePlanId == plan.Id && !i.IsCancelled)) continue;
            }
            else if (end < s.JoiningDate || await db.StudentFeeInvoices.AnyAsync(i => i.StudentId == s.Id && i.PeriodStart == start && !i.IsCancelled))
                continue;
            if (start < plan.ValidFrom && end < plan.ValidFrom) continue;
            if (plan.ValidTo is { } vt && start > vt) continue;

            var inv = new StudentFeeInvoice
            {
                StudentId = s.Id, FeePlanId = plan.Id, PeriodStart = start, PeriodEnd = end,
                DueDate = start.AddDays(plan.DueDays), Amount = s.FeeAmountOverride ?? plan.Amount
            };
            db.StudentFeeInvoices.Add(inv);
            created.Add(inv);
        }
        await db.SaveChangesAsync();
        foreach (var sid in created.Select(i => i.StudentId).Distinct())
            await ApplyCreditAsync(db, sid);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return created.Count;
    }

    public async Task<int> CreateInvoiceAsync(int studentId, DateOnly periodStart, DateOnly periodEnd, DateOnly dueDate, decimal amount, string? remarks)
    {
        await currentUser.EnsureAsync(Policies.FeesRecord);
        if (amount <= 0) throw new BusinessRuleException("Invoice amount must be greater than zero.");
        if (string.IsNullOrWhiteSpace(remarks)) throw new BusinessRuleException("Remarks are required.");
        if (periodEnd < periodStart) throw new BusinessRuleException("Period end must be after period start.");
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        if (await db.StudentFeeInvoices.AnyAsync(i => i.StudentId == studentId && i.PeriodStart == periodStart && !i.IsCancelled))
            throw new BusinessRuleException("An invoice already exists for this student and period.");
        var plan = await db.Students.Where(s => s.Id == studentId).Select(s => s.FeePlanId).FirstOrDefaultAsync();
        var inv = new StudentFeeInvoice
        {
            StudentId = studentId, FeePlanId = plan, PeriodStart = periodStart, PeriodEnd = periodEnd, DueDate = dueDate,
            Amount = Money.Round(amount), Remarks = remarks
        };
        db.StudentFeeInvoices.Add(inv);
        await db.SaveChangesAsync();
        await ApplyCreditAsync(db, studentId);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return inv.Id;
    }

    public async Task AddAdjustmentAsync(int invoiceId, decimal amount, string reason)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        if (amount == 0) throw new BusinessRuleException("Adjustment amount cannot be zero.");
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("A reason is required for an adjustment.");
        await using var db = await dbFactory.CreateAsync();
        var inv = await db.StudentFeeInvoices.Include(i => i.Adjustments).Include(i => i.Allocations).ThenInclude(a => a.Payment)
            .FirstOrDefaultAsync(i => i.Id == invoiceId) ?? throw new BusinessRuleException("Invoice not found.");
        var paid = inv.Allocations.Where(a => a.Payment!.Status == FeePaymentStatus.Posted).Sum(a => a.Amount);
        if (inv.Amount - inv.Adjustments.Sum(a => a.Amount) - amount < paid)
            throw new BusinessRuleException("The adjustment would reduce the amount due below the amount already paid.");
        db.FeeAdjustments.Add(new FeeAdjustment { StudentFeeInvoiceId = invoiceId, Amount = Money.Round(amount), Reason = reason.Trim() });
        await db.SaveChangesAsync();
    }

    public async Task CancelInvoiceAsync(int invoiceId, string reason)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        await using var db = await dbFactory.CreateAsync();
        var inv = await db.StudentFeeInvoices.Include(i => i.Allocations).ThenInclude(a => a.Payment)
            .FirstOrDefaultAsync(i => i.Id == invoiceId) ?? throw new BusinessRuleException("Invoice not found.");
        if (inv.Allocations.Any(a => a.Payment!.Status == FeePaymentStatus.Posted))
            throw new BusinessRuleException("This invoice has payments applied. Reverse the payments before cancelling.");
        inv.IsCancelled = true;
        inv.Remarks = string.IsNullOrWhiteSpace(reason) ? inv.Remarks : $"Cancelled: {reason}";
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Posts a fee receipt in one transaction: financial entry (Coach / Income) + receipt + invoice allocations (oldest first)
    /// + revenue allocation accrual. Any excess remains as student credit.
    /// </summary>
    public async Task<StudentFeePayment> RecordPaymentAsync(FeePaymentInput input)
    {
        await currentUser.EnsureAsync(Policies.FeesRecord);
        if (input.Amount <= 0) throw new BusinessRuleException("Payment amount must be greater than zero.");
        if (decimal.Round(input.Amount, 2) != input.Amount) throw new BusinessRuleException("Amount can have at most two decimal places.");
        if (input.PaymentDate == default) throw new BusinessRuleException("Payment date is required.");
        if (input.PaymentDate > Today) throw new BusinessRuleException("Payment date cannot be in the future.");
        if (input.RequireAllFields)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(input.TransactionReference)) missing.Add("Reference is required.");
            if (string.IsNullOrWhiteSpace(input.Remarks)) missing.Add("Remarks are required.");
            if (missing.Count > 0) throw new BusinessRuleException(string.Join(" ", missing));
        }
        var reference = string.IsNullOrWhiteSpace(input.TransactionReference) ? null : input.TransactionReference.Trim();

        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

        var student = await db.Students.FirstOrDefaultAsync(s => s.Id == input.StudentId) ?? throw new BusinessRuleException("Student not found.");
        if (reference is not null && await db.StudentFeePayments.AnyAsync(p => p.Method == input.Method && p.TransactionReference == reference))
            throw new BusinessRuleException($"A {input.Method} receipt with reference '{reference}' has already been posted.");
        if (!input.ConfirmPossibleDuplicate && await db.StudentFeePayments.AnyAsync(p => p.StudentId == input.StudentId
                && p.PaymentDate == input.PaymentDate && p.Amount == input.Amount && p.Method == input.Method && p.Status == FeePaymentStatus.Posted))
            throw new PossibleDuplicatePaymentException($"A {input.Method} payment of {Money.Inr(input.Amount)} for {student.StudentName} on {input.PaymentDate:dd-MMM-yyyy} already exists. Post anyway?");

        var category = await db.ActivityCategories.Include(c => c.DetailFields).FirstAsync(c => c.Id == SeedData.CoachCategoryId);
        var entry = new FinancialEntry
        {
            EntryDate = input.PaymentDate,
            ActivityCategoryId = category.Id,
            StudentId = student.Id,
            TransactionType = TransactionType.Income,
            Description = string.IsNullOrWhiteSpace(input.Description) ? $"Fee receipt – {student.StudentName}" : input.Description.Trim(),
            Remarks = input.Remarks
        };
        FinancialEntryService.SetPayment(entry, input.Method, TransactionType.Income, input.Amount, reference);
        FinancialEntryService.SetDetails(db, entry, category, input.Details);
        db.FinancialEntries.Add(entry);
        await db.SaveChangesAsync();

        var payment = new StudentFeePayment
        {
            StudentId = student.Id, PaymentDate = input.PaymentDate, Amount = Money.Round(input.Amount), Method = input.Method,
            TransactionReference = reference, Remarks = input.Remarks, FinancialEntryId = entry.Id
        };
        db.StudentFeePayments.Add(payment);
        await db.SaveChangesAsync();

        await ApplyCreditAsync(db, student.Id);
        await allocation.AccrueAsync(db, payment);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return payment;
    }

    /// <summary>Allocates unapplied amounts of posted receipts to open invoices, oldest due date first.</summary>
    internal static async Task ApplyCreditAsync(ApplicationDbContext db, int studentId)
    {
        var payments = await db.StudentFeePayments.Include(p => p.Allocations)
            .Where(p => p.StudentId == studentId && p.Status == FeePaymentStatus.Posted)
            .OrderBy(p => p.PaymentDate).ThenBy(p => p.Id).ToListAsync();
        var invoices = await db.StudentFeeInvoices.Include(i => i.Adjustments).Include(i => i.Allocations).ThenInclude(a => a.Payment)
            .Where(i => i.StudentId == studentId && !i.IsCancelled)
            .OrderBy(i => i.DueDate).ThenBy(i => i.Id).ToListAsync();

        foreach (var p in payments)
        {
            var available = p.Amount - p.Allocations.Sum(a => a.Amount);
            foreach (var inv in invoices)
            {
                if (available <= 0) break;
                var paid = inv.Allocations.Where(a => a.Payment is null || a.Payment.Status == FeePaymentStatus.Posted).Sum(a => a.Amount);
                var balance = FeeRules.BalanceDue(inv.Amount, inv.Adjustments.Sum(a => a.Amount), paid);
                if (balance <= 0) continue;
                var apply = Math.Min(balance, available);
                var existing = p.Allocations.FirstOrDefault(a => a.StudentFeeInvoiceId == inv.Id);
                if (existing is not null) existing.Amount += apply;
                else
                {
                    var alloc = new StudentFeePaymentAllocation { StudentFeePaymentId = p.Id, StudentFeeInvoiceId = inv.Id, Amount = apply, Payment = p };
                    p.Allocations.Add(alloc);
                    inv.Allocations.Add(alloc);
                }
                available -= apply;
            }
        }
    }

    /// <summary>Reverses a receipt with a traceable offsetting entry; never deletes posted payments.</summary>
    public async Task ReversePaymentAsync(int paymentId, Guid version, string reason)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("A reason is required for a reversal.");
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var payment = await db.StudentFeePayments.FirstOrDefaultAsync(p => p.Id == paymentId) ?? throw new BusinessRuleException("Receipt not found.");
        db.Entry(payment).Property(p => p.Version).OriginalValue = version;
        if (payment.Status == FeePaymentStatus.Reversed) throw new BusinessRuleException("This receipt has already been reversed.");

        var entry = await db.FinancialEntries.Include(e => e.Payments).FirstAsync(e => e.Id == payment.FinancialEntryId);
        var reversal = FinancialEntryService.CreateReversal(entry, reason.Trim(), Today);
        reversal.Description = $"Reversal of receipt {payment.ReceiptNumber}";
        db.FinancialEntries.Add(reversal);
        await db.SaveChangesAsync();

        payment.Status = FeePaymentStatus.Reversed;
        payment.ReversedAtUtc = DateTime.UtcNow;
        payment.ReversedBy = db.CurrentUserName;
        payment.ReversalReason = reason.Trim();
        payment.ReversalFinancialEntryId = reversal.Id;
        await allocation.ReverseAsync(db, payment, Today);
        await db.SaveChangesAsync();

        // Freed invoice balances may now be covered by other unapplied credit.
        await ApplyCreditAsync(db, payment.StudentId);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
