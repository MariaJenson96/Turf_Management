using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public record IncomeExpenseRow(DateOnly Period, string Label, decimal GpIncome, decimal CashIncome, decimal GpExpense, decimal CashExpense)
{
    public decimal Income => GpIncome + CashIncome;
    public decimal Expense => GpExpense + CashExpense;
    public decimal Net => Income - Expense;
}

public record ReconciliationRow(PaymentMethod Method, decimal LedgerIncome, decimal LedgerExpense, decimal FeeReceipts,
    decimal FeeReversals, decimal LedgerFeeIncome, decimal SettlementPayouts)
{
    public decimal LedgerNet => LedgerIncome - LedgerExpense;
    /// <summary>Fee receipts (net of reversals) must equal the ledger's fee-linked income for the method.</summary>
    public decimal FeeDifference => FeeReceipts - FeeReversals - LedgerFeeIncome;
}

public class ReportService(IAppDbContextFactory dbFactory, ICurrentUser currentUser)
{
    public async Task<List<IncomeExpenseRow>> IncomeExpenseAsync(DateOnly from, DateOnly to, bool monthly, int? categoryId)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.PaymentTransactions.AsNoTracking()
            .Where(p => !p.FinancialEntry!.IsDeleted && p.FinancialEntry.EntryDate >= from && p.FinancialEntry.EntryDate <= to);
        if (categoryId is { } c) q = q.Where(p => p.FinancialEntry!.ActivityCategoryId == c);
        var data = await q.GroupBy(p => new { p.FinancialEntry!.EntryDate, p.Method, p.TransactionType })
            .Select(g => new { g.Key.EntryDate, g.Key.Method, g.Key.TransactionType, Amount = g.Sum(p => p.Amount) })
            .ToListAsync();

        return data.GroupBy(d => monthly ? new DateOnly(d.EntryDate.Year, d.EntryDate.Month, 1) : d.EntryDate)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                decimal S(PaymentMethod m, TransactionType t) => g.Where(x => x.Method == m && x.TransactionType == t).Sum(x => x.Amount);
                return new IncomeExpenseRow(g.Key, monthly ? g.Key.ToString("MMM yyyy") : g.Key.ToString("dd-MMM-yyyy"),
                    S(PaymentMethod.GPPay, TransactionType.Income), S(PaymentMethod.Cash, TransactionType.Income),
                    S(PaymentMethod.GPPay, TransactionType.Expense), S(PaymentMethod.Cash, TransactionType.Expense));
            }).ToList();
    }

    /// <summary>GP Pay vs Cash reconciliation: ledger totals vs fee receipts and settlement payouts per method.</summary>
    public async Task<List<ReconciliationRow>> ReconciliationAsync(DateOnly from, DateOnly to)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        var ledger = await db.PaymentTransactions.AsNoTracking()
            .Where(p => !p.FinancialEntry!.IsDeleted && p.FinancialEntry.EntryDate >= from && p.FinancialEntry.EntryDate <= to)
            .GroupBy(p => new { p.Method, p.TransactionType }).Select(g => new { g.Key.Method, g.Key.TransactionType, A = g.Sum(p => p.Amount) })
            .ToListAsync();
        var feeEntryIds = db.StudentFeePayments.Select(p => p.FinancialEntryId)
            .Concat(db.StudentFeePayments.Where(p => p.ReversalFinancialEntryId != null).Select(p => p.ReversalFinancialEntryId!.Value));
        var ledgerFee = await db.PaymentTransactions.AsNoTracking()
            .Where(p => feeEntryIds.Contains(p.FinancialEntryId) && p.FinancialEntry!.EntryDate >= from && p.FinancialEntry.EntryDate <= to)
            .GroupBy(p => p.Method).Select(g => new { g.Key, A = g.Sum(p => p.Amount) }).ToDictionaryAsync(x => x.Key, x => x.A);
        var receipts = await db.StudentFeePayments.AsNoTracking().Where(p => p.PaymentDate >= from && p.PaymentDate <= to)
            .GroupBy(p => p.Method).Select(g => new { g.Key, A = g.Sum(p => p.Amount) }).ToDictionaryAsync(x => x.Key, x => x.A);
        var reversals = await db.StudentFeePayments.AsNoTracking()
            .Where(p => p.Status == FeePaymentStatus.Reversed && p.ReversalFinancialEntry!.EntryDate >= from && p.ReversalFinancialEntry.EntryDate <= to)
            .GroupBy(p => p.Method).Select(g => new { g.Key, A = g.Sum(p => p.Amount) }).ToDictionaryAsync(x => x.Key, x => x.A);
        var payouts = await db.Settlements.AsNoTracking()
            .Where(s => s.Status == SettlementStatus.Paid && s.PayoutMethod != null && s.PaidAtUtc != null)
            .Where(s => s.PayoutFinancialEntry != null && s.PayoutFinancialEntry.EntryDate >= from && s.PayoutFinancialEntry.EntryDate <= to)
            .GroupBy(s => s.PayoutMethod!.Value).Select(g => new { g.Key, A = g.Sum(s => s.Amount) }).ToDictionaryAsync(x => x.Key, x => x.A);

        return Enum.GetValues<PaymentMethod>().Select(m => new ReconciliationRow(m,
            ledger.Where(x => x.Method == m && x.TransactionType == TransactionType.Income).Sum(x => x.A),
            ledger.Where(x => x.Method == m && x.TransactionType == TransactionType.Expense).Sum(x => x.A),
            receipts.GetValueOrDefault(m), reversals.GetValueOrDefault(m), ledgerFee.GetValueOrDefault(m), payouts.GetValueOrDefault(m))).ToList();
    }
}
