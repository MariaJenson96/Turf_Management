using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Notifications;
using TurfCoaching.Web.Services;

namespace TurfCoaching.Tests;

[Collection(SqlCollection.Name)]
public class IntegrationTests(SqlServerFixture fx)
{
    private static readonly DateOnly Today = new(2026, 11, 28);
    private readonly TestClock clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

    private ServiceProvider Owner() => fx.Services(clock, Roles.Owner);
    private static T S<T>(IServiceProvider sp) where T : notnull => sp.GetRequiredService<T>();

    private async Task<(int CoachId, int StudentId)> SeedStudentAsync(IServiceProvider sp, decimal fee = 3000m, DateOnly? dob = null,
        ChannelPreference channels = ChannelPreference.None)
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        await S<LookupService>(sp).SaveFeePlanAsync(new FeePlan
        {
            Name = "Plan " + tag, ActivityId = 1, Amount = fee, Frequency = BillingFrequency.Monthly, DueDays = 10, ValidFrom = new(2026, 1, 1), IsActive = true
        });
        var planId = (await S<LookupService>(sp).GetFeePlansAsync()).Single(p => p.Name == "Plan " + tag).Id;
        var coachId = await S<CoachService>(sp).SaveAsync(new Coach
        {
            CoachName = "Coach " + tag, MobileNumber = "9876543210", Email = $"c{tag}@example.com", SpecializationActivityId = 1,
            JoiningDate = new(2026, 1, 1), BaseSalary = 20000m
        });
        var studentId = await S<StudentService>(sp).SaveAsync(new Student
        {
            StudentName = "Student " + tag, MobileNumber = "9123456780", JoiningDate = new(2026, 11, 1), AssignedCoachId = coachId,
            FeePlanId = planId, DateOfBirth = dob, Email = $"s{tag}@example.com", ChannelPreference = channels,
            Gender = Gender.Male, ActivityId = 1
        });
        return (coachId, studentId);
    }

    /// <summary>Turf entries must carry every active detail field: Time Slot (Id 1) and No. of Persons (Id 7).</summary>
    private static List<DetailValue> TurfDetails() => [new(1, "Time Slot", "06:00-07:00"), new(7, "No. of Persons", "5")];

    private static AttendanceSession Session(int coachId, int hour) => new()
    {
        SessionDate = Today, StartTime = new(hour, 0), EndTime = new(hour + 1, 0), CoachId = coachId, ActivityId = 1, Name = "Batch " + hour
    };

    private async Task<int> InvoiceAsync(IServiceProvider sp, int studentId, decimal amount = 3000m)
        => await S<FeeService>(sp).CreateInvoiceAsync(studentId, new(2026, 11, 1), new(2026, 11, 30), new(2026, 11, 10), amount, "Test invoice");

    [SkippableFact]
    public async Task Partial_payment_updates_balance_ledger_and_allocation_without_double_counting()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (coachId, studentId) = await SeedStudentAsync(sp);
        await InvoiceAsync(sp, studentId);

        var payment = await S<FeeService>(sp).RecordPaymentAsync(new FeePaymentInput
        {
            StudentId = studentId, PaymentDate = Today, Amount = 1000m, Method = PaymentMethod.GPPay, TransactionReference = "UPI-" + Guid.NewGuid()
        });

        var invoice = (await S<FeeService>(sp).GetInvoicesAsync(studentId)).Single();
        Assert.Equal(1000m, invoice.Paid);
        Assert.Equal(2000m, invoice.Balance);
        Assert.Equal(InvoiceStatus.Overdue, invoice.Status); // due 10-Nov, today 28-Nov

        var summary = await S<FinancialEntryService>(sp).GetSummaryAsync(new FinanceFilter { StudentId = studentId });
        Assert.Equal(1000m, summary.GpPay.Income);
        Assert.Equal(1000m, summary.TotalIncome);
        Assert.Single(await S<FinancialEntryService>(sp).GetEntriesAsync(new FinanceFilter { StudentId = studentId }));

        var alloc = (await S<AllocationService>(sp).GetStudentAllocationsAsync(Today, Today, coachId)).Single();
        Assert.Equal(1000m, alloc.TotalAmountPaid);
        Assert.Equal(340m, alloc.CoachAmount);
        Assert.Equal(60m, alloc.AdminAmount);
        Assert.Equal(2000m, alloc.RemainingBalance);

        await using var db = fx.CreateContext();
        var line = await db.RevenueAllocationLines.SingleAsync(l => l.StudentFeePaymentId == payment.Id);
        Assert.Equal((34m, 6m, 600m), (line.CoachPercentageApplied, line.AdminPercentageApplied, line.BusinessAmount));
    }

    [SkippableFact]
    public async Task Duplicate_reference_and_suspected_duplicates_are_blocked()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (_, studentId) = await SeedStudentAsync(sp);
        var fees = S<FeeService>(sp);
        var reference = "UPI-" + Guid.NewGuid();
        await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 500, Method = PaymentMethod.GPPay, TransactionReference = reference });
        await Assert.ThrowsAsync<BusinessRuleException>(() => fees.RecordPaymentAsync(new FeePaymentInput
            { StudentId = studentId, PaymentDate = Today, Amount = 700, Method = PaymentMethod.GPPay, TransactionReference = reference }));

        await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 200, Method = PaymentMethod.Cash });
        await Assert.ThrowsAsync<PossibleDuplicatePaymentException>(() => fees.RecordPaymentAsync(new FeePaymentInput
            { StudentId = studentId, PaymentDate = Today, Amount = 200, Method = PaymentMethod.Cash }));
        await fees.RecordPaymentAsync(new FeePaymentInput
            { StudentId = studentId, PaymentDate = Today, Amount = 200, Method = PaymentMethod.Cash, ConfirmPossibleDuplicate = true });
        Assert.Equal(3, (await fees.GetPaymentsAsync(studentId, null, null)).Count);
    }

    [SkippableFact]
    public async Task Overpayment_becomes_credit_and_is_applied_to_the_next_invoice()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (_, studentId) = await SeedStudentAsync(sp);
        await InvoiceAsync(sp, studentId);
        var fees = S<FeeService>(sp);
        await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 4000, Method = PaymentMethod.Cash });

        var row = (await fees.GetOverviewAsync(new FeeFilter())).Single(r => r.StudentId == studentId);
        Assert.Equal(1000m, row.Credit);
        Assert.Equal(0m, row.BalanceDue);

        await fees.CreateInvoiceAsync(studentId, new(2026, 12, 1), new(2026, 12, 31), new(2026, 12, 10), 3000, "December invoice");
        var dec = (await fees.GetInvoicesAsync(studentId)).Single(i => i.PeriodStart.Month == 12);
        Assert.Equal(1000m, dec.Paid);
        Assert.Equal(2000m, dec.Balance);
    }

    [SkippableFact]
    public async Task Reversal_before_settlement_voids_allocation_and_nets_ledger_to_zero()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (coachId, studentId) = await SeedStudentAsync(sp);
        await InvoiceAsync(sp, studentId);
        var fees = S<FeeService>(sp);
        var p = await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 1500, Method = PaymentMethod.Cash });
        var row = (await fees.GetPaymentsAsync(studentId, null, null)).Single();
        await fees.ReversePaymentAsync(p.Id, row.Version, "Cheque bounced");

        Assert.Equal(3000m, (await fees.GetInvoicesAsync(studentId)).Single().Balance);
        var summary = await S<FinancialEntryService>(sp).GetSummaryAsync(new FinanceFilter { StudentId = studentId });
        Assert.Equal(0m, summary.NetBalance);
        Assert.Equal(2, (await S<FinancialEntryService>(sp).GetEntriesAsync(new FinanceFilter { StudentId = studentId })).Count);
        Assert.Empty(await S<AllocationService>(sp).GetStudentAllocationsAsync(Today, Today, coachId));
        var reversedVersion = (await fees.GetPaymentsAsync(studentId, null, null)).Single().Version;
        await Assert.ThrowsAsync<BusinessRuleException>(() => fees.ReversePaymentAsync(p.Id, reversedVersion, "again"));
    }

    [SkippableFact]
    public async Task Settlement_workflow_and_reversal_after_settlement_creates_adjustment()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (coachId, studentId) = await SeedStudentAsync(sp);
        var fees = S<FeeService>(sp);
        var alloc = S<AllocationService>(sp);
        var p = await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 2000, Method = PaymentMethod.Cash });

        await alloc.GenerateDraftSettlementsAsync(new(2026, 11, 1), new(2026, 11, 30));
        var coachSettlement = (await alloc.GetSettlementsAsync(null, null, PayeeType.Coach)).Single(s => s.Payee.StartsWith("Coach") && s.Amount == 680m && s.Status == SettlementStatus.Draft);

        await Assert.ThrowsAsync<BusinessRuleException>(() => alloc.MarkPaidAsync(coachSettlement.Id, coachSettlement.Version, PaymentMethod.Cash, null, true, null));
        await alloc.ApproveAsync(coachSettlement.Id, coachSettlement.Version);
        var approved = (await alloc.GetSettlementsAsync(null, null)).Single(s => s.Id == coachSettlement.Id);
        await alloc.MarkPaidAsync(approved.Id, approved.Version, PaymentMethod.GPPay, "UPI-PAYOUT", true, null);
        var paid = (await alloc.GetSettlementsAsync(null, null)).Single(s => s.Id == coachSettlement.Id);
        Assert.Equal(SettlementStatus.Paid, paid.Status);

        // Reverse the receipt after the coach was paid: the settlement is not changed; an adjustment flows into the next one.
        await fees.ReversePaymentAsync(p.Id, (await fees.GetPaymentsAsync(studentId, null, null)).Single().Version, "Refund");
        await using var db = fx.CreateContext();
        var adj = await db.RevenueAllocationLines.SingleAsync(l => l.StudentFeePaymentId == p.Id && l.Kind == AllocationLineKind.ReversalAdjustment);
        Assert.Equal(-680m, adj.CoachAmount);
        Assert.Equal(680m, (await db.Settlements.SingleAsync(s => s.Id == coachSettlement.Id)).Amount);

        await alloc.GenerateDraftSettlementsAsync(new(2026, 12, 1), new(2026, 12, 31));
        var next = (await alloc.GetSettlementsAsync(new(2026, 12, 1), new(2026, 12, 31), PayeeType.Coach)).Single(s => s.Payee == paid.Payee);
        Assert.Equal(-680m, next.Amount);
    }

    [SkippableFact]
    public async Task New_rule_applies_only_from_its_effective_date()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var db = fx.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var rule = new RevenueAllocationRule { EffectiveFrom = new(2030, 1, 1), CoachPercentage = 30, AdminPercentage = 10 };
        db.RevenueAllocationRules.Add(rule);
        await db.SaveChangesAsync();
        Assert.Equal(34m, (await AllocationService.RuleForAsync(db, new DateOnly(2029, 12, 31))).CoachPercentage);
        Assert.Equal(30m, (await AllocationService.RuleForAsync(db, new DateOnly(2030, 1, 1))).CoachPercentage);
        await tx.RollbackAsync();
    }

    [SkippableFact]
    public async Task Attendance_upserts_and_absence_notifications_follow_rules()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var notifications = S<NotificationService>(sp);
        var settings = await notifications.GetSettingsAsync();
        settings.AutomationEnabled = true;
        settings.SendDelayMinutes = 0;
        await notifications.SaveSettingsAsync(settings);
        try
        {
            var (coachId, absentee) = await SeedStudentAsync(sp, dob: new DateOnly(1995, 1, 1), channels: ChannelPreference.Email);
            var other = await S<StudentService>(sp).SaveAsync(new Student
            {
                StudentName = "Unmarked kid", MobileNumber = "9000000009", JoiningDate = Today, AssignedCoachId = coachId,
                ChannelPreference = ChannelPreference.Email, Email = "u@example.com", Gender = Gender.Female, ActivityId = 1,
                FeePlanId = (await S<StudentService>(sp).GetAsync(absentee))!.FeePlanId
            });
            var att = S<AttendanceService>(sp);
            await Assert.ThrowsAsync<BusinessRuleException>(() => att.CreateSessionAsync(new AttendanceSession { SessionDate = Today, StartTime = new(7, 0), CoachId = coachId }));
            var sessionId = await att.CreateSessionAsync(Session(coachId, 7));
            await Assert.ThrowsAsync<BusinessRuleException>(() => att.CreateSessionAsync(Session(coachId, 7)));

            Assert.Equal(1, await att.MarkAsync(sessionId, [new AttendanceMark(absentee, AttendanceStatus.Absent, null), new AttendanceMark(other, null, null)]));
            Assert.Equal(0, await att.MarkAsync(sessionId, [new AttendanceMark(absentee, AttendanceStatus.Absent, null)])); // no duplicate row

            var sheet = await att.GetSheetAsync(sessionId);
            Assert.Null(sheet.Single(r => r.StudentId == other).Status); // unmarked ≠ absent
            await using (var db = fx.CreateContext())
            {
                Assert.Single(await db.StudentAttendances.Where(a => a.AttendanceSessionId == sessionId).ToListAsync());
                Assert.Empty(await db.NotificationLogs.Where(n => n.StudentId == other).ToListAsync());
                Assert.Equal(NotificationStatus.Pending, (await db.NotificationLogs.SingleAsync(n => n.StudentId == absentee)).Status);
            }

            // Worker sends it
            var email = S<FakeEmailProvider>(sp);
            await S<NotificationProcessor>(sp).ProcessDueAsync(CancellationToken.None);
            Assert.Contains(email.Sent, m => m.Subject.Contains("Student "));
            await using (var db = fx.CreateContext())
                Assert.Equal(NotificationStatus.Sent, (await db.NotificationLogs.SingleAsync(n => n.StudentId == absentee)).Status);

            // Corrected to Excused → no new message; re-marking Absent after Sent does not duplicate
            await att.MarkAsync(sessionId, [new AttendanceMark(absentee, AttendanceStatus.Excused, "Medical")]);
            await att.MarkAsync(sessionId, [new AttendanceMark(absentee, AttendanceStatus.Absent, null)]);
            await using (var db = fx.CreateContext())
                Assert.Single(await db.NotificationLogs.Where(n => n.StudentId == absentee).ToListAsync());

            // Correction away from Absent cancels a pending message
            await att.MarkAsync(sessionId, [new AttendanceMark(other, AttendanceStatus.Absent, null)]);
            await att.MarkAsync(sessionId, [new AttendanceMark(other, AttendanceStatus.Present, null)]);
            await using (var db = fx.CreateContext())
                Assert.Equal(NotificationStatus.Cancelled, (await db.NotificationLogs.SingleAsync(n => n.StudentId == other)).Status);

            // Corrections are audited
            await using (var db = fx.CreateContext())
                Assert.True(await db.AuditLogs.CountAsync(a => a.EntityName == nameof(StudentAttendance) && a.Action == "Modified") >= 3);
        }
        finally
        {
            settings.AutomationEnabled = false;
            settings.SendDelayMinutes = 30;
            await notifications.SaveSettingsAsync(settings);
        }
    }

    [SkippableFact]
    public async Task Transient_failures_retry_then_fail()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var notifications = S<NotificationService>(sp);
        var settings = await notifications.GetSettingsAsync();
        settings.AutomationEnabled = true;
        settings.SendDelayMinutes = 0;
        settings.MaxAttempts = 2;
        await notifications.SaveSettingsAsync(settings);
        try
        {
            var (coachId, studentId) = await SeedStudentAsync(sp, dob: new DateOnly(1995, 1, 1), channels: ChannelPreference.Email);
            var att = S<AttendanceService>(sp);
            var sessionId = await att.CreateSessionAsync(Session(coachId, 8));
            await att.MarkAsync(sessionId, [new AttendanceMark(studentId, AttendanceStatus.Absent, null)]);

            var email = S<FakeEmailProvider>(sp);
            email.NextResults.Enqueue(SendResult.Transient("timeout"));
            email.NextResults.Enqueue(SendResult.Transient("timeout"));
            var processor = S<NotificationProcessor>(sp);
            await processor.ProcessDueAsync(CancellationToken.None);
            await using (var db = fx.CreateContext())
            {
                var log = await db.NotificationLogs.SingleAsync(n => n.StudentId == studentId);
                Assert.Equal((NotificationStatus.Pending, 1), (log.Status, log.AttemptCount));
            }
            clock.Now = clock.Now.AddMinutes(5);
            await processor.ProcessDueAsync(CancellationToken.None);
            int logId;
            await using (var db = fx.CreateContext())
            {
                var log = await db.NotificationLogs.SingleAsync(n => n.StudentId == studentId);
                Assert.Equal((NotificationStatus.Failed, 2), (log.Status, log.AttemptCount));
                logId = log.Id;
            }
            await notifications.RetryAsync(logId);
            await processor.ProcessDueAsync(CancellationToken.None);
            await using (var db = fx.CreateContext())
                Assert.Equal(NotificationStatus.Sent, (await db.NotificationLogs.SingleAsync(n => n.Id == logId)).Status);
        }
        finally
        {
            clock.Now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
            settings.AutomationEnabled = false;
            settings.SendDelayMinutes = 30;
            settings.MaxAttempts = 5;
            await notifications.SaveSettingsAsync(settings);
        }
    }

    [SkippableFact]
    public async Task New_students_get_email_absence_notices_by_default()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (_, studentId) = await SeedStudentAsync(sp); // created without a channel, as the form does
        var student = await S<StudentService>(sp).GetAsync(studentId);
        Assert.Equal((ChannelPreference.Email, NotificationRecipient.Student), (student!.ChannelPreference, student.NotificationRecipient));
        var target = Assert.Single(NotificationService.ResolveTargets(student, Today));
        Assert.Equal((NotificationChannel.Email, student.Email, (string?)null), (target.Channel, target.Address, target.SuppressReason));
    }

    [SkippableFact]
    public async Task Masters_with_history_cannot_be_hard_deleted()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (coachId, studentId) = await SeedStudentAsync(sp);
        await InvoiceAsync(sp, studentId);
        await Assert.ThrowsAsync<BusinessRuleException>(() => S<StudentService>(sp).DeleteAsync(studentId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => S<CoachService>(sp).DeleteAsync(coachId));
        await Assert.ThrowsAsync<BusinessRuleException>(() => S<StudentService>(sp).SetStatusAsync(studentId, StudentStatus.Left));
        await S<StudentService>(sp).SetStatusAsync(studentId, StudentStatus.Inactive);
        Assert.Equal(StudentStatus.Inactive, (await S<StudentService>(sp).GetAsync(studentId))!.Status);
    }

    [SkippableFact]
    public async Task Fee_linked_grid_entries_are_locked_and_manual_entries_soft_delete()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (_, studentId) = await SeedStudentAsync(sp);
        var finance = S<FinancialEntryService>(sp);
        var receiptEntryId = await finance.SaveAsync(new FinancialEntryInput
        {
            EntryDate = Today, CategoryId = 1, StudentId = studentId, Type = TransactionType.Income, Cash = 750, PostAsFeeReceipt = true
        });
        Assert.Single(await S<FeeService>(sp).GetPaymentsAsync(studentId, null, null));
        var receiptRow = (await finance.GetEntriesAsync(new FinanceFilter { StudentId = studentId })).Single();
        Assert.True(receiptRow.IsLocked);
        await Assert.ThrowsAsync<BusinessRuleException>(() => finance.DeleteAsync(receiptEntryId, receiptRow.Version));

        var turfId = await finance.SaveAsync(new FinancialEntryInput
        {
            EntryDate = new(2026, 6, 15), CategoryId = 2, Type = TransactionType.Income, GpPay = 1200, Description = "it-turf-" + studentId,
            Details = TurfDetails()
        });
        var f = new FinanceFilter { Search = "it-turf-" + studentId };
        var turf = (await finance.GetEntriesAsync(f)).Single();
        await finance.DeleteAsync(turfId, turf.Version);
        Assert.Empty(await finance.GetEntriesAsync(f));
        Assert.Equal(0m, (await finance.GetSummaryAsync(f)).TotalIncome);
        await using var db = fx.CreateContext();
        Assert.True((await db.FinancialEntries.IgnoreQueryFilters().SingleAsync(e => e.Id == turfId)).IsDeleted);
    }

    [SkippableFact]
    public async Task Stale_version_raises_concurrency_conflict()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var finance = S<FinancialEntryService>(sp);
        var tag = "conc-" + Guid.NewGuid().ToString("N")[..6];
        // Missing Time Slot / Persons is refused.
        await Assert.ThrowsAsync<BusinessRuleException>(() => finance.SaveAsync(new FinancialEntryInput { EntryDate = new(2026, 5, 1), CategoryId = 2, Cash = 100 }));
        var id = await finance.SaveAsync(new FinancialEntryInput { EntryDate = new(2026, 5, 1), CategoryId = 2, Cash = 100, Description = tag, Details = TurfDetails() });
        var row = (await finance.GetEntriesAsync(new FinanceFilter { Search = tag })).Single();
        var input = new FinancialEntryInput { Id = id, EntryDate = row.EntryDate, CategoryId = 2, Cash = 200, Description = tag, Version = row.Version, Details = TurfDetails() };
        await finance.SaveAsync(input);
        input.Cash = 300; // still holding the old version
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => finance.SaveAsync(input));
    }

    [SkippableFact]
    public async Task Roles_are_enforced_in_services()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var owner = Owner();
        var (_, studentId) = await SeedStudentAsync(owner);

        await using var frontDesk = fx.Services(clock, Roles.FrontDesk);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => S<FinancialEntryService>(frontDesk).SaveAsync(
            new FinancialEntryInput { EntryDate = Today, CategoryId = 2, Cash = 10 }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => S<AllocationService>(frontDesk).GetStudentAllocationsAsync(Today, Today, null));
        // Front desk can collect fees
        await S<FeeService>(frontDesk).RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 100, Method = PaymentMethod.Cash });

        await using var coach = fx.Services(clock, Roles.Coach);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => S<FeeService>(coach).RecordPaymentAsync(
            new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 100, Method = PaymentMethod.Cash }));
        Assert.Null((await S<CoachService>(coach).SearchAsync(new CoachFilter())).First().BaseSalary);

        await using var finance = fx.Services(clock, Roles.Finance);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => S<AllocationService>(finance).ApproveAsync(1, Guid.Empty));
    }

    [SkippableFact]
    public async Task Reconciliation_difference_is_zero()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = Owner();
        var (_, studentId) = await SeedStudentAsync(sp);
        var fees = S<FeeService>(sp);
        await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 900, Method = PaymentMethod.GPPay, TransactionReference = "R-" + Guid.NewGuid() });
        var p = await fees.RecordPaymentAsync(new FeePaymentInput { StudentId = studentId, PaymentDate = Today, Amount = 450, Method = PaymentMethod.Cash });
        await fees.ReversePaymentAsync(p.Id, (await fees.GetPaymentsAsync(studentId, null, null)).Single(x => x.Id == p.Id).Version, "test");
        var recon = await S<ReportService>(sp).ReconciliationAsync(new(2026, 1, 1), new(2026, 12, 31));
        Assert.All(recon, r => Assert.Equal(0m, r.FeeDifference));
    }
}
