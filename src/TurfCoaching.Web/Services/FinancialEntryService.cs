using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public class FinanceFilter
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public int? CategoryId { get; set; }
    public TransactionType? Type { get; set; }
    public PaymentMethod? Method { get; set; }
    public int? StudentId { get; set; }
    public string? Search { get; set; }
}

public record DetailValue(int? FieldId, string Label, string? Value);

public record FinancialEntryRow(
    int Id, DateOnly EntryDate, int CategoryId, string Category, int? StudentId, string? StudentName,
    TransactionType Type, FinancialEntryKind Kind, decimal GpPay, decimal Cash, string? GpReference, string? CashReference,
    string? Description, string? Remarks, bool IsFeeReceipt, bool IsSettlementPayout, bool IsReversed,
    List<DetailValue> Details, Guid Version)
{
    public decimal Income => Type == TransactionType.Income ? GpPay + Cash : 0m;
    public decimal Expense => Type == TransactionType.Expense ? GpPay + Cash : 0m;
    /// <summary>Entry net amount = Income − Expense.</summary>
    public decimal Total => Income - Expense;
    public bool IsLocked => IsFeeReceipt || IsSettlementPayout || Kind == FinancialEntryKind.Reversal || IsReversed;
}

public record MethodSummary(decimal Income, decimal Expense)
{
    public decimal Net => Income - Expense;
}

public record FinancialSummary(MethodSummary GpPay, MethodSummary Cash)
{
    public decimal TotalIncome => GpPay.Income + Cash.Income;
    public decimal TotalExpense => GpPay.Expense + Cash.Expense;
    /// <summary>Net Balance = Total Income − Total Expense.</summary>
    public decimal NetBalance => TotalIncome - TotalExpense;
}

public class FinancialEntryInput
{
    public int Id { get; set; }
    public DateOnly EntryDate { get; set; }
    public int CategoryId { get; set; }
    public int? StudentId { get; set; }
    public TransactionType Type { get; set; } = TransactionType.Income;
    public decimal? GpPay { get; set; }
    public decimal? Cash { get; set; }
    public string? GpReference { get; set; }
    public string? CashReference { get; set; }
    public string? Description { get; set; }
    public string? Remarks { get; set; }
    /// <summary>For coaching income: post as a student fee receipt (applied to invoices, allocations accrued).</summary>
    public bool PostAsFeeReceipt { get; set; } = true;
    /// <summary>Set after the user confirms a suspected duplicate fee receipt.</summary>
    public bool ConfirmPossibleDuplicate { get; set; }
    public List<DetailValue> Details { get; set; } = [];
    public Guid Version { get; set; }
}

public class FinancialEntryService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, FeeService feeService)
{
    public async Task<List<FinancialEntryRow>> GetEntriesAsync(FinanceFilter f)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        var q = Apply(db.FinancialEntries.AsNoTracking(), f);

        var receiptEntryIds = db.StudentFeePayments.Select(p => p.FinancialEntryId);
        var payoutEntryIds = db.Settlements.Where(s => s.PayoutFinancialEntryId != null).Select(s => s.PayoutFinancialEntryId!.Value);
        var reversedIds = db.FinancialEntries.Where(e => e.ReversesEntryId != null).Select(e => e.ReversesEntryId!.Value);

        var rows = await q.OrderByDescending(e => e.EntryDate).ThenByDescending(e => e.Id)
            .Select(e => new
            {
                e.Id, e.EntryDate, e.ActivityCategoryId, Category = e.ActivityCategory!.Name, e.StudentId,
                StudentName = e.Student!.StudentName, e.TransactionType, e.Kind, e.Description, e.Remarks, e.Version,
                Payments = e.Payments.Select(p => new { p.Method, p.Amount, p.Reference }).ToList(),
                Details = e.Details.Select(d => new DetailValue(d.CategoryDetailFieldId, d.Label, d.Value)).ToList(),
                IsReceipt = receiptEntryIds.Contains(e.Id) || db.StudentFeePayments.Any(p => p.ReversalFinancialEntryId == e.Id),
                IsPayout = payoutEntryIds.Contains(e.Id),
                IsReversed = reversedIds.Contains(e.Id)
            }).ToListAsync();

        return rows.Select(r => new FinancialEntryRow(r.Id, r.EntryDate, r.ActivityCategoryId, r.Category, r.StudentId,
            r.StudentName, r.TransactionType, r.Kind,
            r.Payments.Where(p => p.Method == PaymentMethod.GPPay).Sum(p => p.Amount),
            r.Payments.Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.Amount),
            r.Payments.FirstOrDefault(p => p.Method == PaymentMethod.GPPay)?.Reference,
            r.Payments.FirstOrDefault(p => p.Method == PaymentMethod.Cash)?.Reference,
            r.Description, r.Remarks, r.IsReceipt, r.IsPayout, r.IsReversed, r.Details, r.Version)).ToList();
    }

    /// <summary>Summary cards computed from persisted PaymentTransaction rows only (no double counting).</summary>
    public async Task<FinancialSummary> GetSummaryAsync(FinanceFilter f)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        return await SummaryAsync(db, f);
    }

    internal static async Task<FinancialSummary> SummaryAsync(ApplicationDbContext db, FinanceFilter f)
    {
        var entries = Apply(db.FinancialEntries.AsNoTracking(), f).Select(e => e.Id);
        var totals = await db.PaymentTransactions.AsNoTracking()
            .Where(p => entries.Contains(p.FinancialEntryId))
            .GroupBy(p => new { p.Method, p.TransactionType })
            .Select(g => new { g.Key.Method, g.Key.TransactionType, Amount = g.Sum(p => p.Amount) })
            .ToListAsync();
        decimal Sum(PaymentMethod m, TransactionType t) => totals.Where(x => x.Method == m && x.TransactionType == t).Sum(x => x.Amount);
        return new FinancialSummary(
            new MethodSummary(Sum(PaymentMethod.GPPay, TransactionType.Income), Sum(PaymentMethod.GPPay, TransactionType.Expense)),
            new MethodSummary(Sum(PaymentMethod.Cash, TransactionType.Income), Sum(PaymentMethod.Cash, TransactionType.Expense)));
    }

    private static IQueryable<FinancialEntry> Apply(IQueryable<FinancialEntry> q, FinanceFilter f)
    {
        if (f.From is { } from) q = q.Where(e => e.EntryDate >= from);
        if (f.To is { } to) q = q.Where(e => e.EntryDate <= to);
        if (f.CategoryId is { } c) q = q.Where(e => e.ActivityCategoryId == c);
        if (f.Type is { } t) q = q.Where(e => e.TransactionType == t);
        if (f.Method is { } m) q = q.Where(e => e.Payments.Any(p => p.Method == m && p.Amount != 0));
        if (f.StudentId is { } s) q = q.Where(e => e.StudentId == s);
        if (!string.IsNullOrWhiteSpace(f.Search))
            q = q.Where(e => (e.Description ?? "").Contains(f.Search) || (e.Remarks ?? "").Contains(f.Search)
                             || (e.Student != null && e.Student.StudentName.Contains(f.Search)));
        return q;
    }

    public static List<string> Validate(FinancialEntryInput i, ActivityCategory? category)
    {
        var errors = new List<string>();
        if (category is null) errors.Add("Select a category.");
        if (i.EntryDate == default) errors.Add("Date is required.");
        var gp = i.GpPay ?? 0m;
        var cash = i.Cash ?? 0m;
        if (gp < 0 || cash < 0) errors.Add("Amounts cannot be negative. Use Reverse to correct a posted entry.");
        if (gp + cash <= 0) errors.Add("Enter a GP Pay and/or Cash amount.");
        if (decimal.Round(gp, 2) != gp || decimal.Round(cash, 2) != cash) errors.Add("Amounts can have at most two decimal places.");
        if (category is { RequiresStudent: true } && i.StudentId is null)
            errors.Add("Select a student.");
        // Every field shown for the category must be filled.
        if (category is not null)
            foreach (var field in category.DetailFields.Where(f => f.IsActive).OrderBy(f => f.SortOrder))
            {
                var value = i.Details.FirstOrDefault(d => d.FieldId == field.Id)?.Value;
                if (field.FieldType == DetailFieldType.TimeRange)
                {
                    if (!TimeRangeValue.TryParse(value, out _, out _)) errors.Add($"{field.Label}: select a start and a stop time.");
                }
                else if (string.IsNullOrWhiteSpace(value)) errors.Add($"{field.Label} is required.");
            }
        if (category is not null)
            foreach (var field in category.DetailFields.Where(f => f.IsActive && f.FieldType == DetailFieldType.TimeRange))
            {
                var value = i.Details.FirstOrDefault(d => d.FieldId == field.Id)?.Value;
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (TimeRangeValue.TryParse(value, out var from, out var to) && to <= from)
                    errors.Add($"{field.Label}: the end time must be after the start time.");
            }
        if (category is not null)
            foreach (var field in category.DetailFields.Where(f => f.IsActive && f.FieldType == DetailFieldType.Number))
            {
                var value = i.Details.FirstOrDefault(d => d.FieldId == field.Id)?.Value;
                if (string.IsNullOrWhiteSpace(value)) continue;
                var isCount = field.FieldKey == "persons";
                if (!decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 0
                    || (isCount && (n != decimal.Truncate(n) || n < 1 || n > 9999)))
                    errors.Add(isCount ? $"{field.Label}: enter a whole number from 1 to 9999." : $"{field.Label}: enter a valid number.");
            }
        return errors;
    }

    public async Task<int> SaveAsync(FinancialEntryInput input)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        await using var db = await dbFactory.CreateAsync();
        var category = await db.ActivityCategories.Include(c => c.DetailFields).FirstOrDefaultAsync(c => c.Id == input.CategoryId);
        var errors = Validate(input, category);
        if (errors.Count > 0) throw new BusinessRuleException(string.Join(" ", errors));

        var isFeeReceipt = input.Id == 0 && category!.RequiresStudent && input.Type == TransactionType.Income
                           && input.StudentId is not null && input.PostAsFeeReceipt;
        if (isFeeReceipt)
        {
            // Delegate to the fee service so the receipt, invoice allocation and revenue accrual stay in one transaction.
            var gp = input.GpPay ?? 0m;
            var cash = input.Cash ?? 0m;
            if (gp > 0 && cash > 0)
                throw new BusinessRuleException("A fee receipt must use a single payment method. Add a second row for the other method.");
            var payment = await feeService.RecordPaymentAsync(new FeePaymentInput
            {
                StudentId = input.StudentId!.Value,
                PaymentDate = input.EntryDate,
                Amount = gp > 0 ? gp : cash,
                Method = gp > 0 ? PaymentMethod.GPPay : PaymentMethod.Cash,
                TransactionReference = gp > 0 ? input.GpReference : input.CashReference,
                Remarks = input.Remarks,
                Description = input.Description,
                Details = input.Details,
                ConfirmPossibleDuplicate = input.ConfirmPossibleDuplicate
            });
            return payment.FinancialEntryId;
        }

        FinancialEntry entity;
        if (input.Id == 0)
        {
            entity = new FinancialEntry();
            db.FinancialEntries.Add(entity);
        }
        else
        {
            entity = await db.FinancialEntries.Include(e => e.Payments).Include(e => e.Details)
                         .FirstOrDefaultAsync(e => e.Id == input.Id) ?? throw new BusinessRuleException("Entry not found.");
            await EnsureEditableAsync(db, entity);
            db.Entry(entity).Property(e => e.Version).OriginalValue = input.Version;
        }

        entity.EntryDate = input.EntryDate;
        entity.ActivityCategoryId = input.CategoryId;
        entity.StudentId = category!.RequiresStudent ? input.StudentId : null;
        entity.TransactionType = input.Type;
        entity.Description = input.Description?.Trim();
        entity.Remarks = input.Remarks?.Trim();

        SetPayment(entity, PaymentMethod.GPPay, input.Type, input.GpPay ?? 0m, input.GpReference);
        SetPayment(entity, PaymentMethod.Cash, input.Type, input.Cash ?? 0m, input.CashReference);
        SetDetails(db, entity, category, input.Details);

        // Amount-only edits change child rows; force the header to Modified so its concurrency token is always checked.
        if (input.Id != 0 && db.Entry(entity).State == EntityState.Unchanged)
            db.Entry(entity).State = EntityState.Modified;

        await db.SaveChangesAsync();
        return entity.Id;
    }

    internal static void SetPayment(FinancialEntry e, PaymentMethod method, TransactionType type, decimal amount, string? reference)
    {
        var p = e.Payments.FirstOrDefault(x => x.Method == method);
        if (amount == 0)
        {
            if (p is not null) e.Payments.Remove(p);
            return;
        }
        if (p is null) e.Payments.Add(p = new PaymentTransaction { Method = method });
        p.TransactionType = type;
        p.Amount = Money.Round(amount);
        p.Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
    }

    internal static void SetDetails(ApplicationDbContext db, FinancialEntry e, ActivityCategory category, IEnumerable<DetailValue> values)
    {
        db.FinancialEntryDetails.RemoveRange(e.Details);
        e.Details.Clear();
        foreach (var v in values.Where(v => !string.IsNullOrWhiteSpace(v.Value)))
        {
            var field = v.FieldId is { } id ? category.DetailFields.FirstOrDefault(f => f.Id == id) : null;
            e.Details.Add(new FinancialEntryDetail { CategoryDetailFieldId = field?.Id, Label = field?.Label ?? v.Label, Value = v.Value!.Trim() });
        }
    }

    private static async Task EnsureEditableAsync(ApplicationDbContext db, FinancialEntry e)
    {
        if (e.Kind == FinancialEntryKind.Reversal)
            throw new BusinessRuleException("Reversal entries cannot be edited.");
        if (await db.StudentFeePayments.AnyAsync(p => p.FinancialEntryId == e.Id || p.ReversalFinancialEntryId == e.Id))
            throw new BusinessRuleException("This entry is a student fee receipt. Reverse it from Student Fees instead of editing it.");
        if (await db.Settlements.AnyAsync(s => s.PayoutFinancialEntryId == e.Id))
            throw new BusinessRuleException("This entry records a settlement payout and cannot be edited.");
        if (await db.FinancialEntries.AnyAsync(x => x.ReversesEntryId == e.Id))
            throw new BusinessRuleException("This entry has been reversed and cannot be edited.");
    }

    /// <summary>Removes an unposted manual entry (soft delete, audited). Linked or reversed entries cannot be deleted.</summary>
    public async Task DeleteAsync(int id, Guid version)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        await using var db = await dbFactory.CreateAsync();
        var e = await db.FinancialEntries.FirstOrDefaultAsync(x => x.Id == id) ?? throw new BusinessRuleException("Entry not found.");
        await EnsureEditableAsync(db, e);
        db.Entry(e).Property(x => x.Version).OriginalValue = version;
        e.IsDeleted = true;
        await db.SaveChangesAsync();
    }

    /// <summary>Creates an offsetting reversal entry (negative amounts) instead of deleting history.</summary>
    public async Task<int> ReverseAsync(int id, string reason)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("A reason is required for a reversal.");
        await using var db = await dbFactory.CreateAsync();
        var receipt = await db.StudentFeePayments.FirstOrDefaultAsync(p => p.FinancialEntryId == id);
        if (receipt is not null)
        {
            await feeService.ReversePaymentAsync(receipt.Id, receipt.Version, reason);
            return id;
        }
        var e = await db.FinancialEntries.Include(x => x.Payments).FirstOrDefaultAsync(x => x.Id == id)
                ?? throw new BusinessRuleException("Entry not found.");
        await EnsureEditableAsync(db, e);
        var reversal = CreateReversal(e, reason, DateOnly.FromDateTime(AppTime.TodayDateTime));
        db.FinancialEntries.Add(reversal);
        await db.SaveChangesAsync();
        return reversal.Id;
    }

    internal static FinancialEntry CreateReversal(FinancialEntry e, string reason, DateOnly date) => new()
    {
        EntryDate = date,
        ActivityCategoryId = e.ActivityCategoryId,
        StudentId = e.StudentId,
        TransactionType = e.TransactionType,
        Kind = FinancialEntryKind.Reversal,
        ReversesEntryId = e.Id,
        Description = $"Reversal of entry #{e.Id}",
        Remarks = reason,
        Payments = e.Payments.Select(p => new PaymentTransaction
        {
            Method = p.Method, TransactionType = p.TransactionType, Amount = -p.Amount, Reference = null
        }).ToList()
    };
}
