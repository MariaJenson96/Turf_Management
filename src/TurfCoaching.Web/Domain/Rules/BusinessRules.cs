using System.Globalization;
using System.Text.RegularExpressions;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Domain.Rules;

/// <summary>
/// Money policy: all amounts are <see cref="decimal"/> with 2 decimal places, stored as decimal(18,2).
/// Rounding policy: percentage shares are rounded half away from zero to 2 dp; the business remainder
/// is computed by subtraction so that coach + admin + business always equals the base amount exactly.
/// </summary>
public static class Money
{
    public static readonly CultureInfo IndianCulture = CreateIndianCulture();

    private static CultureInfo CreateIndianCulture()
    {
        var c = (CultureInfo)CultureInfo.GetCultureInfo("en-IN").Clone();
        c.NumberFormat.CurrencySymbol = "₹";
        // en-IN grouping: 1,50,000.00
        c.NumberFormat.CurrencyGroupSizes = [3, 2];
        c.NumberFormat.NumberGroupSizes = [3, 2];
        c.NumberFormat.CurrencyPositivePattern = 0;
        c.NumberFormat.CurrencyNegativePattern = 1; // -₹n
        return c;
    }

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public static string Inr(decimal value) => value.ToString("C2", IndianCulture);

    public static string Number(decimal value) => value.ToString("N2", IndianCulture);

    /// <summary>Parses user input with up to 2 decimals (grouping separators allowed). Empty → null.</summary>
    public static bool TryParse(string? input, out decimal? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        var cleaned = input.Replace("₹", "").Replace(",", "").Trim();
        if (!Regex.IsMatch(cleaned, @"^-?\d{1,16}(\.\d{1,2})?$")) return false;
        value = decimal.Parse(cleaned, CultureInfo.InvariantCulture);
        return true;
    }

    public static decimal Percent(decimal amount, decimal percentage) => Round(amount * percentage / 100m);
}

public readonly record struct AllocationSplit(decimal Coach, decimal Admin, decimal Business);

public static class AllocationCalculator
{
    public static AllocationSplit Split(decimal baseAmount, decimal coachPercentage, decimal adminPercentage)
    {
        if (coachPercentage < 0 || adminPercentage < 0 || coachPercentage + adminPercentage > 100)
            throw new ArgumentException("Coach and admin percentages must be between 0 and 100 in total.");
        var coach = Money.Percent(baseAmount, coachPercentage);
        var admin = Money.Percent(baseAmount, adminPercentage);
        return new AllocationSplit(coach, admin, baseAmount - coach - admin);
    }
}

public static class FeeRules
{
    public static decimal BalanceDue(decimal invoiceAmount, decimal adjustments, decimal paid)
        => invoiceAmount - adjustments - paid;

    public static InvoiceStatus Status(decimal invoiceAmount, decimal adjustments, decimal paid, DateOnly dueDate,
        DateOnly today, bool cancelled = false)
    {
        if (cancelled) return InvoiceStatus.Cancelled;
        var due = invoiceAmount - adjustments;
        var balance = due - paid;
        if (balance <= 0) return InvoiceStatus.Paid;
        if (today > dueDate) return InvoiceStatus.Overdue;
        return paid > 0 ? InvoiceStatus.PartiallyPaid : InvoiceStatus.Outstanding;
    }

    /// <summary>Returns [start, end] of the billing period that contains <paramref name="date"/>.</summary>
    public static (DateOnly Start, DateOnly End) Period(BillingFrequency frequency, DateOnly date)
    {
        int months = frequency switch
        {
            BillingFrequency.Monthly => 1,
            BillingFrequency.Quarterly => 3,
            BillingFrequency.HalfYearly => 6,
            BillingFrequency.Yearly => 12,
            _ => 0
        };
        if (months == 0) return (date, date);
        var startMonth = ((date.Month - 1) / months) * months + 1;
        var start = new DateOnly(date.Year, startMonth, 1);
        return (start, start.AddMonths(months).AddDays(-1));
    }
}

/// <summary>
/// The business clock. "Today" and displayed times follow the business time zone (India Standard Time by default,
/// configurable via App:TimeZone), not the server's own time zone — a server running on UTC would otherwise start
/// the next day at 5:30 AM IST.
/// </summary>
public static class AppTime
{
    public static TimeZoneInfo Zone { get; private set; } = Find("Asia/Kolkata");

    public static void Configure(string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId)) Zone = Find(timeZoneId);
    }

    private static TimeZoneInfo Find(string id)
    {
        foreach (var candidate in new[] { id, id == "Asia/Kolkata" ? "India Standard Time" : id })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "India Standard Time", "India Standard Time");
    }

    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);
    /// <summary>Today's date (midnight) in the business time zone.</summary>
    public static DateTime TodayDateTime => Now.Date;
    public static DateOnly Today => DateOnly.FromDateTime(Now);
    public static DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);
}

/// <summary>TimeProvider whose local time zone is the business time zone (used by the services).</summary>
public sealed class AppTimeProvider : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => AppTime.Zone;
}

public static class TimeText
{
    /// <summary>12-hour time with uppercase AM/PM, e.g. "06:00 PM".</summary>
    public static string Of(TimeOnly t) => t.ToString("hh:mm tt", CultureInfo.InvariantCulture);
    public static string Of(DateTime d) => d.ToString("dd-MMM-yyyy hh:mm tt", CultureInfo.InvariantCulture);
}

public static class TimeRangeValue
{
    private static readonly string[] Formats = ["HH:mm", "HH:mm:ss"];

    /// <summary>Parses "HH:mm-HH:mm" (seconds tolerated). Both ends are required.</summary>
    public static bool TryParse(string? value, out TimeOnly from, out TimeOnly to)
    {
        from = to = default;
        var parts = (value ?? "").Split('-');
        return parts.Length == 2
               && TimeOnly.TryParseExact(parts[0].Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out from)
               && TimeOnly.TryParseExact(parts[1].Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out to);
    }
}

public static partial class ContactRules
{
    [GeneratedRegex(@"^(?:\+?91[\-\s]?|0)?[6-9]\d{9}$")]
    private static partial Regex IndianMobileRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}$")]
    private static partial Regex EmailRegex();

    /// <summary>Practical email check: name@domain.tld, no spaces, max 200 characters.</summary>
    public static bool IsValidEmail(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 200 && EmailRegex().IsMatch(value.Trim()) && !value.Contains("..");

    /// <summary>Form message for a mobile number, or null when valid (required field).</summary>
    public static string? MobileError(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : IsValidIndianMobile(value) ? null : "Enter a 10-digit mobile number starting with 6, 7, 8 or 9.";

    /// <summary>Form message for an optional email, or null when empty/valid.</summary>
    public static string? EmailError(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : IsValidEmail(value) ? null : "Enter a valid email address, e.g. name@example.com.";

    public static bool IsValidIndianMobile(string? value)
        => !string.IsNullOrWhiteSpace(value) && IndianMobileRegex().IsMatch(value.Replace(" ", ""));

    /// <summary>Normalises to E.164 (+91XXXXXXXXXX) for WhatsApp.</summary>
    public static string ToE164(string mobile)
    {
        var digits = new string(mobile.Where(char.IsDigit).ToArray());
        return "+91" + digits[^10..];
    }

    public static string Render(string template, IReadOnlyDictionary<string, string> values)
        => values.Aggregate(template, (t, kv) => t.Replace("{" + kv.Key + "}", kv.Value));
}
