using TurfCoaching.Web.Domain.Rules;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Services;

namespace TurfCoaching.Web.Components.Shared;

/// <summary>Common error handling: friendly messages, no database details leaked to the browser.</summary>
public abstract class AppComponentBase : ComponentBase
{
    [Inject] protected ILogger<AppComponentBase> Logger { get; set; } = default!;
    [Inject] protected ICurrentUser CurrentUser { get; set; } = default!;

    protected string? ErrorMessage { get; set; }
    protected string? SuccessMessage { get; set; }
    protected bool Busy { get; set; }

    protected void ClearMessages()
    {
        ErrorMessage = null;
        SuccessMessage = null;
    }

    /// <summary>Runs an action; returns true on success. Duplicate-payment warnings are re-thrown for the caller to confirm.</summary>
    protected async Task<bool> RunAsync(Func<Task> action, string? success = null, bool rethrowDuplicate = false)
    {
        ClearMessages();
        Busy = true;
        try
        {
            await action();
            SuccessMessage = success;
            return true;
        }
        catch (PossibleDuplicatePaymentException) when (rethrowDuplicate) { throw; }
        catch (PossibleDuplicatePaymentException ex) { ErrorMessage = ex.Message; }
        catch (BusinessRuleException ex) { ErrorMessage = ex.Message; }
        catch (UnauthorizedAccessException ex) { ErrorMessage = ex.Message; }
        catch (DbUpdateConcurrencyException)
        {
            ErrorMessage = "This record was changed by someone else. The list has been refreshed – please review and try again.";
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            ErrorMessage = "A record with the same unique value already exists (possible duplicate).";
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 547 })
        {
            ErrorMessage = "This record is linked to other records and cannot be changed this way.";
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unhandled error in {Component}", GetType().Name);
            ErrorMessage = "Something went wrong. The error has been logged; please try again.";
        }
        finally
        {
            Busy = false;
        }
        return false;
    }

    protected static string Inr(decimal v) => Domain.Rules.Money.Inr(v);
    protected static string Inr(decimal? v) => v is null ? "" : Domain.Rules.Money.Inr(v.Value);
    protected static string D(DateOnly? d) => d?.ToString("dd-MMM-yyyy") ?? "";
    protected static string Local(DateTime? utc) => utc is null ? "" : Domain.Rules.TimeText.Of(AppTime.ToLocal(utc.Value));

    protected static DateOnly Today => AppTime.Today;
    protected static DateOnly MonthStart => new(Today.Year, Today.Month, 1);
    protected static DateOnly MonthEnd => MonthStart.AddMonths(1).AddDays(-1);

    /// <summary>Splits PascalCase enum names for display ("OnHold" → "On Hold").</summary>
    protected static string Label<T>(T value) where T : struct, Enum => EnumText.Of(value);
}

public static class EnumText
{
    public static string Of<T>(T value) where T : struct, Enum => value switch
    {
        Domain.Enums.PaymentMethod.GPPay => "GP Pay",
        Domain.Enums.InvoiceStatus.PartiallyPaid => "Partially Paid",
        _ => System.Text.RegularExpressions.Regex.Replace(value.ToString(), "(?<=[a-z])([A-Z])", " $1")
    };
}
