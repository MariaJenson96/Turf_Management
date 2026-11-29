using TurfCoaching.Web.Domain.Rules;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Banking;

namespace TurfCoaching.Web.Services;

public record BankImportResult(int StatementId, DateOnly PeriodFrom, DateOnly PeriodTo, int Imported, int DuplicatesSkipped,
    decimal Deposits, decimal Withdrawals, IReadOnlyList<string> Warnings);

public record BankStatementRow(int Id, string FileName, string? AccountMasked, DateOnly PeriodFrom, DateOnly PeriodTo,
    int Rows, int DuplicatesSkipped, decimal? OpeningBalance, decimal? ClosingBalance, DateTime UploadedAtUtc, string? UploadedBy);

/// <summary>One comparison line (a day, month or year). Difference = bank deposits − app income.</summary>
public record BankReconciliationRow(string Label, DateOnly From, DateOnly To, decimal AppGpPay, decimal AppCash, decimal BankUpi,
    decimal BankCash, decimal BankOther, decimal BankExcluded, int IncomeDays, int UncoveredIncomeDays, bool AnyCoverage)
{
    public decimal AppTotal => AppGpPay + AppCash;
    public decimal BankTotal => BankUpi + BankCash + BankOther;
    public decimal Difference => BankTotal - AppTotal;

    public TallyStatus Status => !AnyCoverage ? TallyStatus.NoBankData
        : UncoveredIncomeDays > 0 ? TallyStatus.PartialBankData
        : Difference == 0 ? TallyStatus.Tally : TallyStatus.NotTally;
}

public record DayAppEntry(int EntryId, string Category, string? Description, decimal GpPay, decimal Cash, bool GpMatched);

public record DayBankCredit(int Id, string Particulars, BankChannel Channel, string? Reference, decimal Deposit, bool IsExcluded,
    string? ExcludedReason, bool Matched);

public record ReconciliationDayDetail(DateOnly Date, bool Covered, BankReconciliationRow Totals, IReadOnlyList<DayAppEntry> AppEntries,
    IReadOnlyList<DayBankCredit> BankCredits, decimal BankWithdrawals);

/// <summary>
/// Compares the income recorded in the app (GP Pay + Cash) with the deposits on uploaded bank statements.
/// Assumption from the business flow: GP Pay income is credited to the bank account directly (UPI) and the day's cash
/// is deposited into the same account, so on a fully reconciled day bank deposits = app income.
/// </summary>
public class BankReconciliationService(IAppDbContextFactory dbFactory, ICurrentUser currentUser)
{
    public const int MaxRangeDays = 366 * 5;

    public async Task<BankImportResult> ImportAsync(string fileName, byte[] content)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        ParsedBankStatement parsed;
        try { parsed = BankStatementParser.Parse(content); }
        catch (BankStatementFormatException ex) { throw new BusinessRuleException(ex.Message); }

        var sha = Convert.ToHexString(SHA256.HashData(content));
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var existing = await db.BankStatements.AsNoTracking().FirstOrDefaultAsync(s => s.FileSha256 == sha);
        if (existing is not null)
            throw new BusinessRuleException($"This statement was already uploaded on {AppTime.ToLocal(existing.CreatedAtUtc):dd-MMM-yyyy} ({existing.FileName}).");

        var hashes = parsed.Transactions.Select(t => t.RowHash).ToList();
        var known = (await db.BankTransactions.Where(t => hashes.Contains(t.RowHash)).Select(t => t.RowHash).ToListAsync()).ToHashSet();
        var statement = new BankStatement
        {
            FileName = SafeName(fileName), FileSha256 = sha, AccountMasked = parsed.AccountMasked,
            PeriodFrom = parsed.PeriodFrom ?? parsed.FirstDate!.Value, PeriodTo = parsed.PeriodTo ?? parsed.LastDate!.Value,
            OpeningBalance = parsed.OpeningBalance, ClosingBalance = parsed.ClosingBalance
        };
        var skipped = 0;
        foreach (var t in parsed.Transactions)
        {
            if (!known.Add(t.RowHash)) { skipped++; continue; }
            statement.Transactions.Add(new BankTransaction
            {
                TxnDate = t.Date, Particulars = t.Particulars.Length > 300 ? t.Particulars[..300] : t.Particulars,
                Reference = t.Reference, Channel = t.Channel, Withdrawal = t.Withdrawal, Deposit = t.Deposit, Balance = t.Balance,
                RowHash = t.RowHash
            });
        }
        statement.TransactionCount = statement.Transactions.Count;
        statement.DuplicateRowsSkipped = skipped;
        db.BankStatements.Add(statement);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return new BankImportResult(statement.Id, statement.PeriodFrom, statement.PeriodTo, statement.TransactionCount, skipped,
            statement.Transactions.Sum(t => t.Deposit), statement.Transactions.Sum(t => t.Withdrawal), parsed.Warnings);
    }

    /// <summary>File name without path; long digit runs (account numbers in bank file names) are masked to the last four digits.</summary>
    public static string SafeName(string name)
    {
        var n = Path.GetFileName((string.IsNullOrWhiteSpace(name) ? "statement.pdf" : name).Replace('\\', '/'));
        n = System.Text.RegularExpressions.Regex.Replace(n, @"\d{8,}", m => BankStatementParser.Mask(m.Value));
        return n.Length > 200 ? n[..200] : n;
    }

    public async Task<List<BankStatementRow>> GetStatementsAsync()
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        return await db.BankStatements.AsNoTracking().OrderByDescending(s => s.PeriodTo).ThenByDescending(s => s.Id)
            .Select(s => new BankStatementRow(s.Id, s.FileName, s.AccountMasked, s.PeriodFrom, s.PeriodTo, s.TransactionCount,
                s.DuplicateRowsSkipped, s.OpeningBalance, s.ClosingBalance, s.CreatedAtUtc, s.CreatedBy))
            .ToListAsync();
    }

    /// <summary>
    /// Removes a statement. Rows that another uploaded statement also covers are moved to that statement
    /// (they were skipped there as duplicates), so overlapping statements keep their data.
    /// </summary>
    public async Task DeleteStatementAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var statement = await db.BankStatements.Include(s => s.Transactions).FirstOrDefaultAsync(s => s.Id == id)
                        ?? throw new BusinessRuleException("Statement not found.");
        var others = await db.BankStatements.Where(s => s.Id != id).ToListAsync();
        foreach (var row in statement.Transactions.ToList())
        {
            var keeper = others.FirstOrDefault(o => o.PeriodFrom <= row.TxnDate && o.PeriodTo >= row.TxnDate);
            if (keeper is null) continue;
            row.BankStatementId = keeper.Id;
            statement.Transactions.Remove(row);
            keeper.TransactionCount++;
        }
        db.BankStatements.Remove(statement);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task SetExcludedAsync(int transactionId, bool excluded, string? reason)
    {
        await currentUser.EnsureAsync(Policies.FinanceEdit);
        if (excluded && string.IsNullOrWhiteSpace(reason)) throw new BusinessRuleException("Enter a reason for excluding this bank credit.");
        await using var db = await dbFactory.CreateAsync();
        var t = await db.BankTransactions.FindAsync(transactionId) ?? throw new BusinessRuleException("Bank transaction not found.");
        t.IsExcluded = excluded;
        t.ExcludedReason = excluded ? reason!.Trim() : null;
        await db.SaveChangesAsync();
    }

    private sealed record DayFigures(decimal Gp, decimal Cash, decimal Upi, decimal BankCash, decimal BankOther, decimal Excluded, bool Covered);

    private static async Task<Dictionary<DateOnly, DayFigures>> DailyAsync(Data.ApplicationDbContext db, DateOnly from, DateOnly to)
    {
        var app = await db.PaymentTransactions.AsNoTracking()
            .Where(p => p.TransactionType == TransactionType.Income && p.FinancialEntry!.EntryDate >= from && p.FinancialEntry.EntryDate <= to)
            .GroupBy(p => new { p.FinancialEntry!.EntryDate, p.Method })
            .Select(g => new { g.Key.EntryDate, g.Key.Method, Amount = g.Sum(p => p.Amount) }).ToListAsync();
        var bank = await db.BankTransactions.AsNoTracking()
            .Where(t => t.TxnDate >= from && t.TxnDate <= to && t.Deposit > 0)
            .GroupBy(t => new { t.TxnDate, t.Channel, t.IsExcluded })
            .Select(g => new { g.Key.TxnDate, g.Key.Channel, g.Key.IsExcluded, Amount = g.Sum(t => t.Deposit) }).ToListAsync();
        var periods = await db.BankStatements.AsNoTracking().Where(s => s.PeriodTo >= from && s.PeriodFrom <= to)
            .Select(s => new { s.PeriodFrom, s.PeriodTo }).ToListAsync();

        var result = new Dictionary<DateOnly, DayFigures>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var day = d;
            decimal A(PaymentMethod m) => app.Where(x => x.EntryDate == day && x.Method == m).Sum(x => x.Amount);
            decimal B(Func<BankChannel, bool> c, bool excluded = false) => bank.Where(x => x.TxnDate == day && x.IsExcluded == excluded && c(x.Channel)).Sum(x => x.Amount);
            result[d] = new DayFigures(A(PaymentMethod.GPPay), A(PaymentMethod.Cash),
                B(c => c == BankChannel.Upi), B(c => c == BankChannel.Cash), B(c => c is not (BankChannel.Upi or BankChannel.Cash)),
                B(_ => true, excluded: true), periods.Any(p => p.PeriodFrom <= day && p.PeriodTo >= day));
        }
        return result;
    }

    private static BankReconciliationRow Row(string label, DateOnly from, DateOnly to, IEnumerable<KeyValuePair<DateOnly, DayFigures>> days)
    {
        var list = days.Select(x => x.Value).ToList();
        return new BankReconciliationRow(label, from, to, list.Sum(x => x.Gp), list.Sum(x => x.Cash), list.Sum(x => x.Upi),
            list.Sum(x => x.BankCash), list.Sum(x => x.BankOther), list.Sum(x => x.Excluded),
            list.Count(x => x.Gp + x.Cash != 0), list.Count(x => x.Gp + x.Cash != 0 && !x.Covered), list.Any(x => x.Covered));
    }

    /// <summary>Comparison rows for the range, grouped by day, month or year. Periods with no activity on either side are omitted.</summary>
    public async Task<List<BankReconciliationRow>> CompareAsync(DateOnly from, DateOnly to, ReconciliationGroup group)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        if (to < from) throw new BusinessRuleException("The 'To' date must be on or after the 'From' date.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays) throw new BusinessRuleException("Choose a range of five years or less.");
        await using var db = await dbFactory.CreateAsync();
        var days = await DailyAsync(db, from, to);

        IEnumerable<BankReconciliationRow> rows = group switch
        {
            ReconciliationGroup.Month => days.GroupBy(d => new DateOnly(d.Key.Year, d.Key.Month, 1)).Select(g =>
                Row(g.Key.ToString("MMM yyyy"), Max(g.Key, from), Min(g.Key.AddMonths(1).AddDays(-1), to), g)),
            ReconciliationGroup.Year => days.GroupBy(d => d.Key.Year).Select(g =>
                Row(g.Key.ToString(), Max(new DateOnly(g.Key, 1, 1), from), Min(new DateOnly(g.Key, 12, 31), to), g)),
            _ => days.Select(d => Row(d.Key.ToString("dd-MMM-yyyy (ddd)"), d.Key, d.Key, [d]))
        };
        return rows.Where(r => r.AppTotal != 0 || r.BankTotal != 0 || r.BankExcluded != 0).ToList();
    }

    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;
    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;

    /// <summary>App income entries and bank credits of one day. GP Pay entries are matched to UPI credits of the same amount.</summary>
    public async Task<ReconciliationDayDetail> GetDayAsync(DateOnly date)
    {
        await currentUser.EnsureAsync(Policies.FinanceView);
        await using var db = await dbFactory.CreateAsync();
        var days = await DailyAsync(db, date, date);
        var totals = Row(date.ToString("dd-MMM-yyyy (ddd)"), date, date, days);

        var entries = await db.FinancialEntries.AsNoTracking()
            .Where(e => e.EntryDate == date && e.TransactionType == TransactionType.Income)
            .OrderBy(e => e.Id)
            .Select(e => new
            {
                e.Id, Category = e.ActivityCategory!.Name, Student = e.Student != null ? e.Student.StudentName : null, e.Description,
                Gp = e.Payments.Where(p => p.Method == PaymentMethod.GPPay).Sum(p => (decimal?)p.Amount) ?? 0m,
                Cash = e.Payments.Where(p => p.Method == PaymentMethod.Cash).Sum(p => (decimal?)p.Amount) ?? 0m
            }).ToListAsync();
        var credits = await db.BankTransactions.AsNoTracking().Where(t => t.TxnDate == date && t.Deposit > 0)
            .OrderBy(t => t.Id).ToListAsync();
        var withdrawals = await db.BankTransactions.AsNoTracking().Where(t => t.TxnDate == date).SumAsync(t => t.Withdrawal);

        // Greedy amount matching: each GP Pay entry to one unused, included UPI credit with the same amount.
        var usedCredits = new HashSet<int>();
        var matchedEntries = new HashSet<int>();
        foreach (var e in entries.Where(e => e.Gp > 0).OrderByDescending(e => e.Gp))
        {
            var credit = credits.FirstOrDefault(c => !c.IsExcluded && c.Channel == BankChannel.Upi && c.Deposit == e.Gp && !usedCredits.Contains(c.Id));
            if (credit is null) continue;
            usedCredits.Add(credit.Id);
            matchedEntries.Add(e.Id);
        }

        return new ReconciliationDayDetail(date, days[date].Covered, totals,
            entries.Select(e => new DayAppEntry(e.Id, e.Category, e.Student ?? e.Description, e.Gp, e.Cash, matchedEntries.Contains(e.Id))).ToList(),
            credits.Select(c => new DayBankCredit(c.Id, c.Particulars, c.Channel, c.Reference, c.Deposit, c.IsExcluded, c.ExcludedReason,
                usedCredits.Contains(c.Id))).ToList(),
            withdrawals);
    }
}
