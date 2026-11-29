using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

/// <summary>Student-wise allocation view row. Amounts only – no percentages and no business-share column.</summary>
public record StudentAllocationRow(int StudentId, string StudentName, string? CoachName, decimal TotalAmountPaid,
    decimal CoachAmount, decimal AdminAmount, decimal RemainingBalance);

public record CoachAllocationRow(int? CoachId, string CoachName, int Students, decimal FeesCollected, decimal CoachAmount,
    decimal Settled, decimal Unsettled);

public record AllocationLineRow(int Id, DateOnly AccrualDate, string ReceiptNumber, string StudentName, string? CoachName,
    AllocationLineKind Kind, decimal BaseAmount, decimal CoachAmount, decimal AdminAmount, bool IsVoided,
    string? CoachSettlement, string? AdminSettlement);

public record SettlementRow(int Id, string SettlementNumber, PayeeType PayeeType, string Payee, DateOnly PeriodStart,
    DateOnly PeriodEnd, decimal Amount, SettlementStatus Status, string? ApprovedBy, DateTime? ApprovedAtUtc, string? PaidBy,
    DateTime? PaidAtUtc, PaymentMethod? PayoutMethod, string? PayoutReference, int Lines, Guid Version);

public record AllocationTotals(decimal FeesCollected, decimal CoachAmount, decimal AdminAmount);

public class AllocationService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, TimeProvider clock)
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    // ---------- Accrual (called inside the fee posting transaction) ----------

    internal static async Task<RevenueAllocationRule> RuleForAsync(ApplicationDbContext db, DateOnly date)
        => await db.RevenueAllocationRules
               .Where(r => r.EffectiveFrom <= date && (r.EffectiveTo == null || r.EffectiveTo >= date))
               .OrderByDescending(r => r.EffectiveFrom).FirstOrDefaultAsync()
           ?? throw new BusinessRuleException($"No revenue allocation rule is effective on {date:dd-MMM-yyyy}.");

    /// <summary>
    /// Coach share goes to the student's primary coach effective on the payment date (assignment history),
    /// falling back to the currently assigned coach. Unassigned accruals can be re-attributed before settlement.
    /// </summary>
    internal static async Task<int?> ResolveCoachAsync(ApplicationDbContext db, int studentId, DateOnly date)
    {
        var fromHistory = await db.StudentCoachAssignments
            .Where(a => a.StudentId == studentId && a.IsPrimary && a.EffectiveFrom <= date && (a.EffectiveTo == null || a.EffectiveTo >= date))
            .OrderByDescending(a => a.EffectiveFrom).Select(a => (int?)a.CoachId).FirstOrDefaultAsync();
        return fromHistory ?? await db.Students.Where(s => s.Id == studentId).Select(s => s.AssignedCoachId).FirstOrDefaultAsync();
    }

    internal async Task AccrueAsync(ApplicationDbContext db, StudentFeePayment payment)
    {
        var rule = await RuleForAsync(db, payment.PaymentDate);
        var split = AllocationCalculator.Split(payment.Amount, rule.CoachPercentage, rule.AdminPercentage);
        db.RevenueAllocationLines.Add(new RevenueAllocationLine
        {
            StudentFeePaymentId = payment.Id,
            StudentId = payment.StudentId,
            CoachId = await ResolveCoachAsync(db, payment.StudentId, payment.PaymentDate),
            RevenueAllocationRuleId = rule.Id,
            Kind = AllocationLineKind.Accrual,
            AccrualDate = payment.PaymentDate,
            BaseAmount = payment.Amount,
            CoachPercentageApplied = rule.CoachPercentage,
            AdminPercentageApplied = rule.AdminPercentage,
            CoachAmount = split.Coach,
            AdminAmount = split.Admin,
            BusinessAmount = split.Business
        });
    }

    /// <summary>
    /// Unsettled accruals are voided. If any part was already settled, a negative adjustment line is created
    /// (same rule snapshot) and flows into the next settlement — finalized settlements are never silently changed.
    /// </summary>
    internal Task ReverseAsync(ApplicationDbContext db, StudentFeePayment payment, DateOnly date) => ReverseLineAsync(db, payment, date);

    private static async Task ReverseLineAsync(ApplicationDbContext db, StudentFeePayment payment, DateOnly date)
    {
        var line = await db.RevenueAllocationLines
            .FirstOrDefaultAsync(l => l.StudentFeePaymentId == payment.Id && l.Kind == AllocationLineKind.Accrual);
        if (line is null) return;
        if (line.CoachSettlementId is null && line.AdminSettlementId is null)
        {
            line.IsVoided = true;
            return;
        }
        db.RevenueAllocationLines.Add(new RevenueAllocationLine
        {
            StudentFeePaymentId = payment.Id,
            StudentId = line.StudentId,
            CoachId = line.CoachId,
            RevenueAllocationRuleId = line.RevenueAllocationRuleId,
            Kind = AllocationLineKind.ReversalAdjustment,
            AccrualDate = date,
            BaseAmount = -line.BaseAmount,
            CoachPercentageApplied = line.CoachPercentageApplied,
            AdminPercentageApplied = line.AdminPercentageApplied,
            CoachAmount = -line.CoachAmount,
            AdminAmount = -line.AdminAmount,
            BusinessAmount = -line.BusinessAmount
        });
    }

    // ---------- Views ----------

    private static IQueryable<RevenueAllocationLine> ActiveLines(ApplicationDbContext db, DateOnly from, DateOnly to, int? coachId)
    {
        var q = db.RevenueAllocationLines.AsNoTracking().Where(l => !l.IsVoided && l.AccrualDate >= from && l.AccrualDate <= to);
        if (coachId is { } c) q = q.Where(l => l.CoachId == c);
        return q;
    }

    public async Task<List<StudentAllocationRow>> GetStudentAllocationsAsync(DateOnly from, DateOnly to, int? coachId)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var grouped = await ActiveLines(db, from, to, coachId)
            .GroupBy(l => new { l.StudentId, l.Student!.StudentName })
            .Select(g => new
            {
                g.Key.StudentId, g.Key.StudentName,
                Paid = g.Sum(l => l.BaseAmount), Coach = g.Sum(l => l.CoachAmount), Admin = g.Sum(l => l.AdminAmount)
            }).ToListAsync();
        var ids = grouped.Select(g => g.StudentId).ToList();
        var coaches = await db.Students.Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, Coach = s.AssignedCoach!.CoachName })
            .ToDictionaryAsync(x => x.Id, x => x.Coach);
        var due = (await db.StudentFeeInvoices.Where(i => ids.Contains(i.StudentId) && !i.IsCancelled)
                .Select(i => new
                {
                    i.StudentId,
                    Balance = i.Amount - (i.Adjustments.Sum(a => (decimal?)a.Amount) ?? 0m)
                              - (i.Allocations.Where(a => a.Payment!.Status == FeePaymentStatus.Posted).Sum(a => (decimal?)a.Amount) ?? 0m)
                }).ToListAsync())
            .GroupBy(i => i.StudentId).ToDictionary(g => g.Key, g => g.Sum(i => i.Balance));

        return grouped.OrderBy(g => g.StudentName).Select(g => new StudentAllocationRow(g.StudentId, g.StudentName,
            coaches.GetValueOrDefault(g.StudentId), g.Paid, g.Coach, g.Admin, Math.Max(0, due.GetValueOrDefault(g.StudentId)))).ToList();
    }

    public async Task<List<CoachAllocationRow>> GetCoachAllocationsAsync(DateOnly from, DateOnly to)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var rows = await ActiveLines(db, from, to, null)
            .GroupBy(l => new { l.CoachId, Name = l.Coach != null ? l.Coach.CoachName : null })
            .Select(g => new
            {
                g.Key.CoachId, g.Key.Name, Students = g.Select(l => l.StudentId).Distinct().Count(),
                Fees = g.Sum(l => l.BaseAmount), Coach = g.Sum(l => l.CoachAmount),
                Settled = g.Where(l => l.CoachSettlementId != null && l.CoachSettlement!.Status != SettlementStatus.Cancelled).Sum(l => l.CoachAmount)
            }).ToListAsync();
        return rows.OrderBy(r => r.Name ?? "~").Select(r => new CoachAllocationRow(r.CoachId, r.Name ?? "Unassigned", r.Students,
            r.Fees, r.Coach, r.Settled, r.Coach - r.Settled)).ToList();
    }

    public async Task<AllocationTotals> GetTotalsAsync(DateOnly from, DateOnly to, int? coachId)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var lines = ActiveLines(db, from, to, coachId);
        return new AllocationTotals(await lines.SumAsync(l => l.BaseAmount), await lines.SumAsync(l => l.CoachAmount),
            await lines.SumAsync(l => l.AdminAmount));
    }

    /// <summary>Traceability: allocation lines with their underlying receipts.</summary>
    public async Task<List<AllocationLineRow>> GetLinesAsync(DateOnly from, DateOnly to, int? coachId, int? studentId)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.RevenueAllocationLines.AsNoTracking().Where(l => l.AccrualDate >= from && l.AccrualDate <= to);
        if (coachId is { } c) q = q.Where(l => l.CoachId == c);
        if (studentId is { } s) q = q.Where(l => l.StudentId == s);
        return await q.OrderByDescending(l => l.AccrualDate).ThenByDescending(l => l.Id).Select(l => new AllocationLineRow(
            l.Id, l.AccrualDate, l.Payment!.ReceiptNumber, l.Student!.StudentName, l.Coach != null ? l.Coach.CoachName : null, l.Kind,
            l.BaseAmount, l.CoachAmount, l.AdminAmount, l.IsVoided,
            l.CoachSettlement != null ? l.CoachSettlement.SettlementNumber : null,
            l.AdminSettlement != null ? l.AdminSettlement.SettlementNumber : null)).ToListAsync();
    }

    // ---------- Settlements ----------

    public async Task<List<SettlementRow>> GetSettlementsAsync(DateOnly? from, DateOnly? to, PayeeType? type = null)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.Settlements.AsNoTracking().AsQueryable();
        if (from is { } f) q = q.Where(s => s.PeriodEnd >= f);
        if (to is { } t) q = q.Where(s => s.PeriodStart <= t);
        if (type is { } p) q = q.Where(s => s.PayeeType == p);
        return await q.OrderByDescending(s => s.PeriodStart).ThenBy(s => s.PayeeType).ThenBy(s => s.Id).Select(s => new SettlementRow(
            s.Id, s.SettlementNumber, s.PayeeType, s.PayeeType == PayeeType.Admin ? "Admin" : s.Coach!.CoachName, s.PeriodStart,
            s.PeriodEnd, s.Amount, s.Status, s.ApprovedBy, s.ApprovedAtUtc, s.PaidBy, s.PaidAtUtc, s.PayoutMethod, s.PayoutReference,
            db.RevenueAllocationLines.Count(l => l.CoachSettlementId == s.Id || l.AdminSettlementId == s.Id), s.Version)).ToListAsync();
    }

    /// <summary>Re-attributes unsettled accruals that have no coach (e.g. student was assigned later).</summary>
    public async Task<int> ReattributeUnassignedAsync()
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var lines = await db.RevenueAllocationLines.Where(l => l.CoachId == null && l.CoachSettlementId == null && !l.IsVoided).ToListAsync();
        var n = 0;
        foreach (var l in lines)
        {
            l.CoachId = await ResolveCoachAsync(db, l.StudentId, l.AccrualDate);
            if (l.CoachId is not null) n++;
        }
        await db.SaveChangesAsync();
        return n;
    }

    /// <summary>Creates draft coach settlements (per coach) and an admin settlement for all unsettled accruals up to the period end.</summary>
    public async Task<int> GenerateDraftSettlementsAsync(DateOnly periodStart, DateOnly periodEnd)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        if (periodEnd < periodStart) throw new BusinessRuleException("Period end must be after period start.");
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var created = 0;

        var coachLines = await db.RevenueAllocationLines
            .Where(l => !l.IsVoided && l.CoachSettlementId == null && l.CoachId != null && l.AccrualDate <= periodEnd)
            .ToListAsync();
        foreach (var group in coachLines.GroupBy(l => l.CoachId!.Value))
        {
            var s = new Settlement
            {
                PayeeType = PayeeType.Coach, CoachId = group.Key, PeriodStart = periodStart, PeriodEnd = periodEnd,
                Amount = group.Sum(l => l.CoachAmount)
            };
            db.Settlements.Add(s);
            foreach (var l in group) l.CoachSettlement = s;
            created++;
        }

        var adminLines = await db.RevenueAllocationLines
            .Where(l => !l.IsVoided && l.AdminSettlementId == null && l.AccrualDate <= periodEnd).ToListAsync();
        if (adminLines.Count > 0)
        {
            var s = new Settlement
            {
                PayeeType = PayeeType.Admin, PeriodStart = periodStart, PeriodEnd = periodEnd, Amount = adminLines.Sum(l => l.AdminAmount)
            };
            db.Settlements.Add(s);
            foreach (var l in adminLines) l.AdminSettlement = s;
            created++;
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return created;
    }

    public async Task ApproveAsync(int id, Guid version)
    {
        await currentUser.EnsureAsync(Policies.PayoutApprove);
        await using var db = await dbFactory.CreateAsync();
        var s = await LoadForUpdate(db, id, version);
        if (s.Status != SettlementStatus.Draft) throw new BusinessRuleException("Only draft settlements can be approved.");
        s.Status = SettlementStatus.Approved;
        s.ApprovedAtUtc = DateTime.UtcNow;
        s.ApprovedBy = db.CurrentUserName;
        await db.SaveChangesAsync();
    }

    /// <summary>Records the actual payout. Optionally posts an Expense entry in the financial grid.</summary>
    public async Task MarkPaidAsync(int id, Guid version, PaymentMethod method, string? reference, bool recordExpense, string? remarks)
    {
        await currentUser.EnsureAsync(Policies.PayoutApprove);
        if (method == PaymentMethod.GPPay && string.IsNullOrWhiteSpace(reference))
            throw new BusinessRuleException("Transaction reference is required for GP Pay payouts.");
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var s = await LoadForUpdate(db, id, version);
        if (s.Status != SettlementStatus.Approved) throw new BusinessRuleException("Settlement must be approved before it is marked paid.");
        if (recordExpense && s.Amount > 0)
        {
            var payee = s.PayeeType == PayeeType.Admin ? "Admin" : await db.Coaches.Where(c => c.Id == s.CoachId).Select(c => c.CoachName).FirstAsync();
            var entry = new FinancialEntry
            {
                EntryDate = Today, ActivityCategoryId = SeedData.CoachCategoryId, TransactionType = TransactionType.Expense,
                Description = $"{(s.PayeeType == PayeeType.Admin ? "Admin" : "Coach")} settlement {s.SettlementNumber} – {payee}",
                Remarks = remarks
            };
            FinancialEntryService.SetPayment(entry, method, TransactionType.Expense, s.Amount, reference);
            db.FinancialEntries.Add(entry);
            s.PayoutFinancialEntry = entry;
        }
        s.Status = SettlementStatus.Paid;
        s.PaidAtUtc = DateTime.UtcNow;
        s.PaidBy = db.CurrentUserName;
        s.PayoutMethod = method;
        s.PayoutReference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        s.Remarks = remarks;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>Cancels a draft and releases its lines. Approved/paid settlements are corrected via adjustments only.</summary>
    public async Task CancelDraftAsync(int id, Guid version)
    {
        await currentUser.EnsureAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var s = await LoadForUpdate(db, id, version);
        if (s.Status != SettlementStatus.Draft) throw new BusinessRuleException("Only draft settlements can be cancelled.");
        var lines = await db.RevenueAllocationLines.Where(l => l.CoachSettlementId == id || l.AdminSettlementId == id).ToListAsync();
        foreach (var l in lines)
        {
            if (l.CoachSettlementId == id) l.CoachSettlementId = null;
            if (l.AdminSettlementId == id) l.AdminSettlementId = null;
        }
        s.Status = SettlementStatus.Cancelled;
        await db.SaveChangesAsync();
    }

    private static async Task<Settlement> LoadForUpdate(ApplicationDbContext db, int id, Guid version)
    {
        var s = await db.Settlements.FirstOrDefaultAsync(x => x.Id == id) ?? throw new BusinessRuleException("Settlement not found.");
        db.Entry(s).Property(x => x.Version).OriginalValue = version;
        return s;
    }
}
