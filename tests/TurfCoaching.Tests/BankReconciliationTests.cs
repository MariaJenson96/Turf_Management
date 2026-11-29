using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Banking;
using TurfCoaching.Web.Services;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace TurfCoaching.Tests;

/// <summary>Builds a synthetic e-statement PDF in the bank's layout (Date | Particulars | Withdrawals | Deposits | Balance).</summary>
public static class SampleStatementPdf
{
    public record Line(DateOnly Date, string Particulars, decimal Withdrawal, decimal Deposit);

    public static byte[] Build(DateOnly from, DateOnly to, decimal opening, IEnumerable<Line> lines, string account = "123456789012345")
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        string N(decimal v) => v.ToString("#,##0.00", CultureInfo.InvariantCulture);
        var y = 800.0;
        void Text(string s, double x) => page.AddText(s, 8, new PdfPoint(x, y), font);

        Text($"Statement for account number {account} Between {from:dd-MM-yyyy} and {to:dd-MM-yyyy}", 60); y -= 30;
        Text("Name", 30); Text("SAMPLE TURF", 120); y -= 30;
        Text("Date", 40); Text("Particulars", 150); Text("Withdrawals", 330); Text("Deposits", 420); Text("Balance(INR)", 500); y -= 14;
        Text("Opening Balance", 330); Text(N(opening), 500); y -= 14;
        var balance = opening;
        foreach (var l in lines)
        {
            balance += l.Deposit - l.Withdrawal;
            Text(l.Date.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture), 30);
            Text(l.Particulars, 100);
            if (l.Withdrawal > 0) Text(N(l.Withdrawal), 340);
            if (l.Deposit > 0) Text(N(l.Deposit), 425);
            Text(N(balance), 500);
            y -= 14;
        }
        Text("Closing Balance", 330); Text(N(balance), 500); y -= 30;
        Text("*This is an auto generated e-statement and does not require any signature.", 80);
        return builder.Build();
    }
}

public class BankStatementParserTests
{
    private static readonly DateOnly Day = new(2024, 3, 10);

    [Fact]
    public void Parses_period_balances_and_classifies_rows()
    {
        var pdf = SampleStatementPdf.Build(Day, Day, 4120.75m,
        [
            new(Day, "UPI/700000000001/CUSTOMER ONE/SBIN/UPI", 0, 400),
            new(Day, "MBank/IMPSP2A To OWNER/700000000002/Transfe", 300, 0),
            new(Day, "IMPS Charge", 5.90m, 0),
            new(Day, "BY CASH DEPOSIT - SELF", 0, 600)
        ]);
        var s = BankStatementParser.Parse(pdf);

        Assert.Equal("XXXXXXXXXXX2345", s.AccountMasked);
        Assert.Equal((Day, Day), (s.PeriodFrom!.Value, s.PeriodTo!.Value));
        Assert.Equal(4120.75m, s.OpeningBalance);
        Assert.Equal(4120.75m + 400 - 300 - 5.90m + 600, s.ClosingBalance);
        Assert.Equal(4, s.Transactions.Count);
        Assert.Empty(s.Warnings);
        Assert.Equal((0m, 400m, BankChannel.Upi, "700000000001"), (s.Transactions[0].Withdrawal, s.Transactions[0].Deposit, s.Transactions[0].Channel, s.Transactions[0].Reference));
        Assert.Equal((300m, 0m, BankChannel.Imps), (s.Transactions[1].Withdrawal, s.Transactions[1].Deposit, s.Transactions[1].Channel));
        Assert.Equal(BankChannel.Charges, s.Transactions[2].Channel);
        Assert.Equal((600m, BankChannel.Cash), (s.Transactions[3].Deposit, s.Transactions[3].Channel));
    }

    [Fact]
    public void Rejects_non_pdf_and_pdf_without_transactions()
    {
        Assert.Throws<BankStatementFormatException>(() => BankStatementParser.Parse("hello"u8.ToArray()));
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4).AddText("Just a letter", 10, new PdfPoint(50, 700), builder.AddStandard14Font(Standard14Font.Helvetica));
        var ex = Assert.Throws<BankStatementFormatException>(() => BankStatementParser.Parse(builder.Build()));
        Assert.Contains("No transactions", ex.Message);
    }

    [Fact]
    public void Account_numbers_in_file_names_are_masked()
        => Assert.Equal("ACSTMT_XXXXXXXXXXX2345_XXXXXX3210.pdf", BankReconciliationService.SafeName(@"C:\fakepath\ACSTMT_123456789012345_9876543210.pdf"));

    [Fact]
    public void Status_rules()
    {
        BankReconciliationRow R(decimal app, decimal bank, int uncovered = 0, bool covered = true)
            => new("x", Day, Day, app, 0, bank, 0, 0, 0, app != 0 ? 1 : 0, uncovered, covered);
        Assert.Equal(TallyStatus.Tally, R(1000, 1000).Status);
        Assert.Equal(TallyStatus.NotTally, R(1000, 900).Status);
        Assert.Equal(-100m, R(1000, 900).Difference);
        Assert.Equal(TallyStatus.NoBankData, R(1000, 0, 1, covered: false).Status);
        Assert.Equal(TallyStatus.PartialBankData, R(1000, 1000, 1).Status);
    }
}

[Collection(SqlCollection.Name)]
public class BankReconciliationIntegrationTests(SqlServerFixture fx)
{
    private readonly TestClock clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    private static List<DetailValue> TurfDetails() => [new(1, "Time Slot", "06:00-07:00"), new(7, "No. of Persons", "5")];

    private static async Task AddIncomeAsync(IServiceProvider sp, DateOnly date, decimal gp, decimal cash, string tag)
    {
        var finance = sp.GetRequiredService<FinancialEntryService>();
        if (gp > 0) await finance.SaveAsync(new FinancialEntryInput { EntryDate = date, CategoryId = 2, GpPay = gp, Description = tag, Details = TurfDetails() });
        if (cash > 0) await finance.SaveAsync(new FinancialEntryInput { EntryDate = date, CategoryId = 2, Cash = cash, Description = tag, Details = TurfDetails() });
    }

    [SkippableFact]
    public async Task Scenario_400_gpay_600_cash_deposited_tallies_and_shortfall_is_flagged()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = fx.Services(clock, Roles.Owner);
        var recon = sp.GetRequiredService<BankReconciliationService>();
        var d1 = new DateOnly(2023, 6, 1);
        var d2 = d1.AddDays(1);
        var d3 = d1.AddDays(2);

        // Day 1: 400 GP Pay + 600 cash; the cash is deposited the same evening. Day 2: 1000 income, only 900 reaches the bank.
        await AddIncomeAsync(sp, d1, 400, 600, "recon-d1");
        await AddIncomeAsync(sp, d2, 500, 500, "recon-d2");
        await AddIncomeAsync(sp, d3, 0, 250, "recon-d3"); // no statement uploaded for day 3

        var pdf = SampleStatementPdf.Build(d1, d2, 1000m,
        [
            new(d1, "UPI/111111111111/CUSTOMER A/SBIN/UPI", 0, 400),
            new(d1, "BY CASH DEPOSIT - ADMIN", 0, 600),
            new(d2, "UPI/222222222222/CUSTOMER B/HDFC/UPI", 0, 500),
            new(d2, "BY CASH DEPOSIT - ADMIN", 0, 400),
            new(d2, "UPI/333333333333/OWNER OWN A/C/SBIN/UPI", 0, 20000),
            new(d2, "MBank/IMPSP2A To OWNER/700000000002/Transfe", 20000, 0)
        ]);
        var import = await recon.ImportAsync("statement.pdf", pdf);
        Assert.Equal(6, import.Imported);

        var days = await recon.CompareAsync(d1, d3, ReconciliationGroup.Day);
        var r1 = days.Single(r => r.From == d1);
        Assert.Equal((1000m, 1000m, TallyStatus.Tally), (r1.AppTotal, r1.BankTotal, r1.Status));
        Assert.Equal((400m, 600m), (r1.BankUpi, r1.BankCash));

        // Owner's own 20,000 transfer makes day 2 not tally until it is excluded; then the 100 cash shortfall remains.
        var r2 = days.Single(r => r.From == d2);
        Assert.Equal(TallyStatus.NotTally, r2.Status);
        var detail = await recon.GetDayAsync(d2);
        var ownerCredit = detail.BankCredits.Single(c => c.Deposit == 20000);
        await Assert.ThrowsAsync<BusinessRuleException>(() => recon.SetExcludedAsync(ownerCredit.Id, true, ""));
        await recon.SetExcludedAsync(ownerCredit.Id, true, "Owner's own transfer");
        r2 = (await recon.CompareAsync(d2, d2, ReconciliationGroup.Day)).Single();
        Assert.Equal((1000m, 900m, -100m, TallyStatus.NotTally, 20000m), (r2.AppTotal, r2.BankTotal, r2.Difference, r2.Status, r2.BankExcluded));

        // GP Pay 500 matched to the 500 UPI credit.
        detail = await recon.GetDayAsync(d2);
        Assert.Contains(detail.AppEntries, e => e.GpPay == 500 && e.GpMatched);

        var r3 = days.Single(r => r.From == d3);
        Assert.Equal(TallyStatus.NoBankData, r3.Status);

        var month = (await recon.CompareAsync(d1, d3, ReconciliationGroup.Month)).Single();
        Assert.Equal((2250m, 1900m, TallyStatus.PartialBankData, 1), (month.AppTotal, month.BankTotal, month.Status, month.UncoveredIncomeDays));
        var year = (await recon.CompareAsync(new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), ReconciliationGroup.Year)).Single();
        Assert.Equal("2023", year.Label);
    }

    [SkippableFact]
    public async Task Same_file_is_rejected_and_overlapping_rows_are_not_double_counted()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var sp = fx.Services(clock, Roles.Owner);
        var recon = sp.GetRequiredService<BankReconciliationService>();
        var d = new DateOnly(2023, 7, 1);
        var first = SampleStatementPdf.Build(d, d, 0, [new(d, "UPI/444444444444/CUSTOMER C/SBIN/UPI", 0, 750)]);
        await recon.ImportAsync("day1.pdf", first);
        await Assert.ThrowsAsync<BusinessRuleException>(() => recon.ImportAsync("day1-again.pdf", first));

        var overlapping = SampleStatementPdf.Build(d, d.AddDays(1), 0,
            [new(d, "UPI/444444444444/CUSTOMER C/SBIN/UPI", 0, 750), new(d.AddDays(1), "UPI/555555555555/CUSTOMER D/SBIN/UPI", 0, 250)]);
        var result = await recon.ImportAsync("week.pdf", overlapping);
        Assert.Equal((1, 1), (result.Imported, result.DuplicatesSkipped));

        var rows = await recon.CompareAsync(d, d.AddDays(1), ReconciliationGroup.Day);
        Assert.Equal(750m, rows.Single(r => r.From == d).BankTotal);

        // Deleting the first statement keeps its row under the overlapping one.
        var firstId = (await recon.GetStatementsAsync()).Single(s => s.FileName == "day1.pdf").Id;
        await recon.DeleteStatementAsync(firstId);
        rows = await recon.CompareAsync(d, d.AddDays(1), ReconciliationGroup.Day);
        Assert.Equal(750m, rows.Single(r => r.From == d).BankTotal);
    }

    [SkippableFact]
    public async Task Only_finance_editors_can_upload()
    {
        Skip.IfNot(fx.Available, "TURF_TEST_SQL not set");
        await using var desk = fx.Services(clock, Roles.FrontDesk);
        var d = new DateOnly(2023, 8, 1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => desk.GetRequiredService<BankReconciliationService>()
            .ImportAsync("x.pdf", SampleStatementPdf.Build(d, d, 0, [new(d, "UPI/666666666666/X/SBIN/UPI", 0, 10)])));
        await using var coach = fx.Services(clock, Roles.Coach);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => coach.GetRequiredService<BankReconciliationService>().CompareAsync(d, d, ReconciliationGroup.Day));
    }
}
