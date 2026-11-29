using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Services;

namespace TurfCoaching.Tests;

public class MoneyTests
{
    [Theory]
    [InlineData("150000", "₹1,50,000.00")]
    [InlineData("1234567.5", "₹12,34,567.50")]
    [InlineData("0", "₹0.00")]
    [InlineData("-500", "-₹500.00")]
    public void Inr_uses_indian_grouping(string value, string expected)
        => Assert.Equal(expected, Money.Inr(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("1,500.50", true, "1500.50")]
    [InlineData("₹ 2,000", true, "2000")]
    [InlineData("12.345", false, null)]
    [InlineData("abc", false, null)]
    [InlineData("1.2.3", false, null)]
    [InlineData("", true, null)]
    public void TryParse_accepts_up_to_two_decimals(string input, bool ok, string? expected)
    {
        Assert.Equal(ok, Money.TryParse(input, out var value));
        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), value);
    }

    [Fact]
    public void Round_is_half_away_from_zero() => Assert.Equal(0.13m, Money.Round(0.125m));
}

public class AllocationCalculatorTests
{
    [Fact]
    public void Confirmed_rule_34_and_6_percent()
    {
        var split = AllocationCalculator.Split(1000m, 34m, 6m);
        Assert.Equal(340m, split.Coach);
        Assert.Equal(60m, split.Admin);
        Assert.Equal(600m, split.Business);
    }

    [Theory]
    [InlineData("333.33")]
    [InlineData("0.01")]
    [InlineData("1999.99")]
    [InlineData("12345.67")]
    public void Parts_always_add_up_to_base_amount(string amount)
    {
        var a = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        var s = AllocationCalculator.Split(a, 34m, 6m);
        Assert.Equal(a, s.Coach + s.Admin + s.Business);
        Assert.Equal(Money.Round(a * 0.34m), s.Coach);
    }

    [Fact]
    public void Rejects_percentages_over_100() => Assert.Throws<ArgumentException>(() => AllocationCalculator.Split(100, 80, 30));
}

public class FeeRuleTests
{
    private static readonly DateOnly Due = new(2026, 11, 10);

    [Theory]
    [InlineData(0, "2026-11-05", InvoiceStatus.Outstanding)]
    [InlineData(1000, "2026-11-05", InvoiceStatus.PartiallyPaid)]
    [InlineData(3000, "2026-11-05", InvoiceStatus.Paid)]
    [InlineData(1000, "2026-11-11", InvoiceStatus.Overdue)]
    [InlineData(3000, "2026-12-01", InvoiceStatus.Paid)]
    public void Status_from_amounts_and_due_date(decimal paid, string today, InvoiceStatus expected)
        => Assert.Equal(expected, FeeRules.Status(3000, 0, paid, Due, DateOnly.Parse(today)));

    [Fact]
    public void Adjustment_reduces_amount_due()
    {
        Assert.Equal(InvoiceStatus.Paid, FeeRules.Status(3000, 500, 2500, Due, Due));
        Assert.Equal(500m, FeeRules.BalanceDue(3000, 500, 2000));
    }

    [Theory]
    [InlineData(BillingFrequency.Monthly, "2026-11-17", "2026-11-01", "2026-11-30")]
    [InlineData(BillingFrequency.Quarterly, "2026-11-17", "2026-10-01", "2026-12-31")]
    [InlineData(BillingFrequency.HalfYearly, "2026-03-02", "2026-01-01", "2026-06-30")]
    [InlineData(BillingFrequency.Yearly, "2026-03-02", "2026-01-01", "2026-12-31")]
    public void Billing_periods(BillingFrequency f, string date, string start, string end)
    {
        var (s, e) = FeeRules.Period(f, DateOnly.Parse(date));
        Assert.Equal(DateOnly.Parse(start), s);
        Assert.Equal(DateOnly.Parse(end), e);
    }
}

public class ContactRuleTests
{
    [Theory]
    [InlineData("9876543210", true)]
    [InlineData("+91 98765 43210", true)]
    [InlineData("09876543210", true)]
    [InlineData("5876543210", false)]
    [InlineData("98765", false)]
    [InlineData("", false)]
    public void Indian_mobile_validation(string value, bool valid) => Assert.Equal(valid, ContactRules.IsValidIndianMobile(value));

    [Theory]
    [InlineData("name@example.com", true)]
    [InlineData("first.last+tag@mail.co.in", true)]
    [InlineData("name@example", false)]
    [InlineData("name example@x.com", false)]
    [InlineData("name@@example.com", false)]
    [InlineData("name@exa..mple.com", false)]
    [InlineData("9876543210", false)]
    public void Email_validation(string value, bool valid) => Assert.Equal(valid, ContactRules.IsValidEmail(value));

    [Fact]
    public void Optional_email_and_required_mobile_messages()
    {
        Assert.Null(ContactRules.EmailError(null));
        Assert.Null(ContactRules.EmailError("a@b.in"));
        Assert.NotNull(ContactRules.EmailError("abc"));
        Assert.Null(ContactRules.MobileError("9876543210"));
        Assert.NotNull(ContactRules.MobileError("12345"));
    }

    [Fact]
    public void E164_normalisation() => Assert.Equal("+919876543210", ContactRules.ToE164("098765 43210"));
}

public class NotificationTargetTests
{
    private static readonly DateOnly On = new(2026, 11, 28);

    private static Student Minor() => new()
    {
        Id = 1, StudentName = "Kid", MobileNumber = "9123456780", DateOfBirth = new DateOnly(2014, 1, 1),
        GuardianMobile = "9000000001", GuardianEmail = "parent@example.com", Email = "kid@example.com",
        NotificationRecipient = NotificationRecipient.Student, ChannelPreference = ChannelPreference.Both
    };

    [Fact]
    public void Minor_is_redirected_to_guardian()
    {
        var targets = NotificationService.ResolveTargets(Minor(), On);
        Assert.All(targets, t => Assert.Equal(NotificationRecipient.Guardian, t.RecipientType));
        Assert.Contains(targets, t => t.Channel == NotificationChannel.Email && t.Address == "parent@example.com" && t.SuppressReason is null);
    }

    [Fact]
    public void WhatsApp_requires_opt_in()
    {
        var s = Minor();
        Assert.Equal("No WhatsApp opt-in recorded.", NotificationService.ResolveTargets(s, On).Single(t => t.Channel == NotificationChannel.WhatsApp).SuppressReason);
        s.Consents.Add(new ContactConsent { Channel = NotificationChannel.WhatsApp, ContactValue = "+919000000001", IsOptedIn = true });
        Assert.Null(NotificationService.ResolveTargets(s, On).Single(t => t.Channel == NotificationChannel.WhatsApp).SuppressReason);
        s.Consents[0].IsOptedIn = false;
        Assert.Equal("WhatsApp number has opted out.", NotificationService.ResolveTargets(s, On).Single(t => t.Channel == NotificationChannel.WhatsApp).SuppressReason);
    }

    [Fact]
    public void Email_opt_out_is_respected()
    {
        var s = Minor();
        s.Consents.Add(new ContactConsent { Channel = NotificationChannel.Email, ContactValue = "PARENT@example.com", IsOptedIn = false });
        Assert.Equal("Email address has opted out.", NotificationService.ResolveTargets(s, On).Single(t => t.Channel == NotificationChannel.Email).SuppressReason);
    }

    [Fact]
    public void Adult_both_recipients_produces_one_target_per_recipient_and_channel()
    {
        var s = Minor();
        s.DateOfBirth = new DateOnly(1990, 1, 1);
        s.NotificationRecipient = NotificationRecipient.Both;
        Assert.Equal(4, NotificationService.ResolveTargets(s, On).Count);
    }

    [Fact]
    public void No_channel_selected_is_suppressed()
    {
        var s = Minor();
        s.ChannelPreference = ChannelPreference.None;
        Assert.All(NotificationService.ResolveTargets(s, On), t => Assert.NotNull(t.SuppressReason));
    }
}

public class FinancialEntryValidationTests
{
    private static ActivityCategory Coach => new() { Id = SeedData.CoachCategoryId, Name = "Coach", RequiresStudent = true };
    private static ActivityCategory Turf => new()
    {
        Id = SeedData.TurfCategoryId, Name = "Turf",
        DetailFields = [new CategoryDetailField { Id = 9, Label = "Slot", IsRequired = true, IsActive = true }]
    };

    [Fact]
    public void Negative_and_zero_amounts_rejected()
    {
        var input = new FinancialEntryInput { EntryDate = new(2026, 11, 1), CategoryId = 3, GpPay = -5 };
        Assert.Contains(FinancialEntryService.Validate(input, new ActivityCategory { Id = 3 }), e => e.Contains("negative"));
        input.GpPay = 0;
        Assert.Contains(FinancialEntryService.Validate(input, new ActivityCategory { Id = 3 }), e => e.Contains("Enter a GP Pay"));
    }

    [Fact]
    public void Coaching_income_requires_student()
        => Assert.Contains(FinancialEntryService.Validate(new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100 }, Coach),
            e => e.Contains("student"));

    [Fact]
    public void Required_detail_fields_enforced()
    {
        var input = new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100 };
        Assert.Contains(FinancialEntryService.Validate(input, Turf), e => e.Contains("Slot is required"));
        input.Details.Add(new DetailValue(9, "Slot", "6-7 PM"));
        Assert.Empty(FinancialEntryService.Validate(input, Turf));
    }

    private static ActivityCategory TurfWithSlot => new()
    {
        Id = SeedData.TurfCategoryId, Name = "Turf",
        DetailFields = [new CategoryDetailField { Id = 1, Label = "Time Slot", FieldType = DetailFieldType.TimeRange, IsActive = true }]
    };

    [Theory]
    [InlineData("18:00-20:00", null)]
    [InlineData("18:00:00-20:00:00", null)]
    [InlineData("20:00-18:00", "end time must be after")]
    [InlineData("18:00-", "select a start and a stop time")]
    [InlineData("6-8 PM", "select a start and a stop time")]
    public void Time_slot_range_is_validated(string value, string? error)
    {
        var input = new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100, Details = [new DetailValue(1, "Time Slot", value)] };
        var errors = FinancialEntryService.Validate(input, TurfWithSlot);
        if (error is null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(error));
    }

    [Theory]
    [InlineData("12", null)]
    [InlineData("0", "whole number")]
    [InlineData("2.5", "whole number")]
    [InlineData("abc", "whole number")]
    [InlineData("10000", "whole number")]
    public void Persons_must_be_a_whole_number(string value, string? error)
    {
        var cat = new ActivityCategory
        {
            Id = SeedData.SwimmingPoolCategoryId, Name = "Swimming Pool",
            DetailFields = [new CategoryDetailField { Id = 5, FieldKey = "persons", Label = "No. of Persons", FieldType = DetailFieldType.Number, IsActive = true }]
        };
        var input = new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100, Details = [new DetailValue(5, "No. of Persons", value)] };
        var errors = FinancialEntryService.Validate(input, cat);
        if (error is null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(error));
    }

    [Theory]
    [InlineData(18, 30, "06:30 PM")]
    [InlineData(0, 0, "12:00 AM")]
    [InlineData(12, 5, "12:05 PM")]
    [InlineData(9, 0, "09:00 AM")]
    public void Times_display_in_12_hour_format_with_AM_PM(int h, int m, string expected)
        => Assert.Equal(expected, TimeText.Of(new TimeOnly(h, m)));

    [Fact]
    public void Business_clock_uses_india_time()
    {
        // 19:00 UTC on 28-Nov is already 00:30 on 29-Nov in India.
        Assert.Equal(new DateTime(2026, 11, 29, 0, 30, 0), AppTime.ToLocal(new DateTime(2026, 11, 28, 19, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(TimeSpan.FromHours(5.5), AppTime.Zone.BaseUtcOffset);
    }

    [Fact]
    public void Time_range_parses_24_hour_values()
    {
        Assert.True(TimeRangeValue.TryParse("06:30-08:00", out var from, out var to));
        Assert.Equal((new TimeOnly(6, 30), new TimeOnly(8, 0)), (from, to));
    }

    [Fact]
    public void Every_active_detail_field_and_coach_student_are_required()
    {
        var turf = new ActivityCategory
        {
            Id = SeedData.TurfCategoryId, Name = "Turf",
            DetailFields =
            [
                new CategoryDetailField { Id = 1, Label = "Time Slot", FieldType = DetailFieldType.TimeRange, IsActive = true, SortOrder = 1 },
                new CategoryDetailField { Id = 7, FieldKey = "persons", Label = "No. of Persons", FieldType = DetailFieldType.Number, IsActive = true, SortOrder = 4 },
                new CategoryDetailField { Id = 2, Label = "Hours", FieldType = DetailFieldType.Number, IsActive = false }
            ]
        };
        var errors = FinancialEntryService.Validate(new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100 }, turf);
        Assert.Contains(errors, e => e.Contains("Time Slot: select a start and a stop time"));
        Assert.Contains(errors, e => e.Contains("No. of Persons is required"));
        Assert.DoesNotContain(errors, e => e.Contains("Hours"));

        var coachExpense = new FinancialEntryInput { EntryDate = new(2026, 11, 1), Cash = 100, Type = TransactionType.Expense };
        Assert.Contains(FinancialEntryService.Validate(coachExpense, Coach), e => e.Contains("Select a student"));
    }

    [Fact]
    public void Student_and_coach_forms_require_every_field()
    {
        var studentErrors = StudentService.Validate(new Student { StudentName = "A", MobileNumber = "9876543210", JoiningDate = new(2026, 1, 1) }).ToList();
        foreach (var expected in new[] { "Email is required", "Select a gender", "Select a sport", "Select an assigned coach", "Select a fee plan" })
            Assert.Contains(studentErrors, e => e.Contains(expected));
        var coachErrors = CoachService.Validate(new Coach { CoachName = "B", MobileNumber = "9876543210", JoiningDate = new(2026, 1, 1), BaseSalary = 1000 }).ToList();
        Assert.Contains(coachErrors, e => e.Contains("Email is required"));
        Assert.Contains(coachErrors, e => e.Contains("Select a specialization"));
    }

    [Fact]
    public void Row_totals_are_income_minus_expense()
    {
        var row = new FinancialEntryRow(1, default, 2, "Turf", null, null, TransactionType.Expense, FinancialEntryKind.Normal, 200, 300,
            null, null, null, null, false, false, false, [], Guid.Empty);
        Assert.Equal(0, row.Income);
        Assert.Equal(500, row.Expense);
        Assert.Equal(-500, row.Total);
    }
}
