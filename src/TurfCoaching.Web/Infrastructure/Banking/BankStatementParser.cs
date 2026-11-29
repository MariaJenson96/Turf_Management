using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TurfCoaching.Web.Domain.Enums;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace TurfCoaching.Web.Infrastructure.Banking;

public record ParsedBankTransaction(DateOnly Date, string Particulars, decimal Withdrawal, decimal Deposit, decimal? Balance,
    BankChannel Channel, string? Reference)
{
    /// <summary>Stable identity used to skip rows already imported from an overlapping statement.</summary>
    public string RowHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Date:yyyy-MM-dd}|{Particulars}|{Withdrawal.ToString(CultureInfo.InvariantCulture)}|{Deposit.ToString(CultureInfo.InvariantCulture)}|{Balance?.ToString(CultureInfo.InvariantCulture)}")));
}

public record ParsedBankStatement(string? AccountMasked, DateOnly? PeriodFrom, DateOnly? PeriodTo, decimal? OpeningBalance,
    decimal? ClosingBalance, IReadOnlyList<ParsedBankTransaction> Transactions, IReadOnlyList<string> Warnings)
{
    public DateOnly? FirstDate => Transactions.Count == 0 ? null : Transactions.Min(t => t.Date);
    public DateOnly? LastDate => Transactions.Count == 0 ? null : Transactions.Max(t => t.Date);
}

public class BankStatementFormatException(string message) : Exception(message);

/// <summary>
/// Reads text-based bank e-statements laid out as Date | Particulars | Withdrawals | Deposits | Balance
/// (e.g. Tamilnad Mercantile Bank). Each transaction line ends with "amount balance"; whether the amount is a
/// deposit or a withdrawal is decided from the balance movement, falling back to the column position.
/// The uploaded file itself is never stored.
/// </summary>
public static partial class BankStatementParser
{
    public const long MaxFileBytes = 10 * 1024 * 1024;

    [GeneratedRegex(@"^(?<date>\d{2}-[A-Za-z]{3}-\d{4})\s+(?<part>.*?)\s+(?<amt>-?[\d,]+\.\d{2})\s+(?<bal>-?[\d,]+\.\d{2})(?:\s*(?<crdr>Cr|Dr))?$")]
    private static partial Regex TxnLine();

    [GeneratedRegex(@"Opening Balance\s+(?<bal>-?[\d,]+\.\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex OpeningLine();

    [GeneratedRegex(@"Closing Balance\s+(?<bal>-?[\d,]+\.\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingLine();

    [GeneratedRegex(@"Between\s+(?<from>\d{2}-\d{2}-\d{4})\s+and\s+(?<to>\d{2}-\d{2}-\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex PeriodLine();

    [GeneratedRegex(@"account\s+(?:number|no\.?)\s*:?\s*(?<acc>\d{6,20})", RegexOptions.IgnoreCase)]
    private static partial Regex AccountLine();

    [GeneratedRegex(@"^(?:UPI|IMPS|NEFT|RTGS)/(?<ref>\d{6,})/", RegexOptions.IgnoreCase)]
    private static partial Regex RefPrefix();

    [GeneratedRegex(@"/(?<ref>\d{9,})/", RegexOptions.IgnoreCase)]
    private static partial Regex RefAnywhere();

    public static ParsedBankStatement Parse(byte[] pdf)
    {
        if (pdf.Length == 0) throw new BankStatementFormatException("The file is empty.");
        if (pdf.Length > MaxFileBytes) throw new BankStatementFormatException("The file is larger than 10 MB.");
        if (pdf.Length < 5 || Encoding.ASCII.GetString(pdf, 0, 5) != "%PDF-") throw new BankStatementFormatException("The file is not a PDF.");

        List<TextLine> lines;
        try
        {
            using var doc = PdfDocument.Open(pdf);
            lines = doc.GetPages().SelectMany(ReadLines).ToList();
        }
        catch (Exception ex) when (ex is not BankStatementFormatException)
        {
            throw new BankStatementFormatException("The PDF could not be read. Upload the bank's e-statement PDF (not a scanned image or a password-protected file).");
        }
        return ParseLines(lines);
    }

    /// <summary>A line of text with the X position of each amount, for column fallback.</summary>
    public record TextLine(string Text, IReadOnlyList<(string Word, double CenterX)> Words);

    private static IEnumerable<TextLine> ReadLines(Page page)
    {
        var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        // Group words whose baselines are within 2pt into one visual line, top to bottom, left to right.
        var groups = new List<List<Word>>();
        foreach (var w in words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
        {
            var g = groups.FirstOrDefault(x => Math.Abs(x[0].BoundingBox.Bottom - w.BoundingBox.Bottom) <= 2.0);
            if (g is null) groups.Add([w]); else g.Add(w);
        }
        foreach (var g in groups)
        {
            var ordered = g.OrderBy(w => w.BoundingBox.Left).ToList();
            yield return new TextLine(string.Join(' ', ordered.Select(w => w.Text)),
                ordered.Select(w => (w.Text, (w.BoundingBox.Left + w.BoundingBox.Right) / 2)).ToList());
        }
    }

    public static ParsedBankStatement ParseLines(IReadOnlyList<TextLine> lines)
    {
        var warnings = new List<string>();
        string? account = null;
        DateOnly? from = null, to = null;
        decimal? opening = null, closing = null;
        double? withdrawalX = null, depositX = null;
        var txns = new List<ParsedBankTransaction>();
        decimal? previousBalance = null;

        var lastTxnIndex = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = Regex.Replace(line.Text, @"\s+", " ").Trim();
            if (account is null && AccountLine().Match(text) is { Success: true } am) account = Mask(am.Groups["acc"].Value);
            if (from is null && PeriodLine().Match(text) is { Success: true } pm)
            {
                from = ParseNumericDate(pm.Groups["from"].Value);
                to = ParseNumericDate(pm.Groups["to"].Value);
            }
            if (withdrawalX is null && text.Contains("Withdrawals", StringComparison.OrdinalIgnoreCase) && text.Contains("Deposits", StringComparison.OrdinalIgnoreCase))
            {
                withdrawalX = line.Words.FirstOrDefault(w => w.Word.StartsWith("Withdrawal", StringComparison.OrdinalIgnoreCase)).CenterX;
                depositX = line.Words.FirstOrDefault(w => w.Word.StartsWith("Deposit", StringComparison.OrdinalIgnoreCase)).CenterX;
            }
            if (OpeningLine().Match(text) is { Success: true } om)
            {
                opening = Amount(om.Groups["bal"].Value);
                previousBalance = opening;
                continue;
            }
            if (ClosingLine().Match(text) is { Success: true } cm)
            {
                closing = Amount(cm.Groups["bal"].Value);
                continue;
            }

            var m = TxnLine().Match(text);
            if (!m.Success)
            {
                // Wrapped particulars: a continuation line directly after a transaction, without a date or amounts.
                if (txns.Count > 0 && i == lastTxnIndex + 1 && text.Length < 80 && !text.StartsWith('*')
                    && !Regex.IsMatch(text, @"\d{2}-[A-Za-z]{3}-\d{4}|\d+\.\d{2}"))
                {
                    var last = txns[^1];
                    txns[^1] = last with { Particulars = (last.Particulars + " " + text).Trim() };
                }
                continue;
            }
            lastTxnIndex = i;

            var date = DateOnly.ParseExact(m.Groups["date"].Value, "dd-MMM-yyyy", CultureInfo.InvariantCulture);
            var particulars = m.Groups["part"].Value.Trim();
            var amount = Amount(m.Groups["amt"].Value);
            var balance = Amount(m.Groups["bal"].Value);
            if (m.Groups["crdr"].Value.Equals("Dr", StringComparison.OrdinalIgnoreCase)) balance = -balance;

            bool isDeposit;
            if (previousBalance is { } prev && (Math.Abs(prev + amount - balance) < 0.005m || Math.Abs(prev - amount - balance) < 0.005m))
                isDeposit = Math.Abs(prev + amount - balance) < 0.005m;
            else
            {
                var amountWord = line.Words.LastOrDefault(w => w.Word.Replace(",", "") == m.Groups["amt"].Value.Replace(",", ""));
                isDeposit = withdrawalX is { } wx && depositX is { } dx && amountWord.Word is not null
                    ? Math.Abs(amountWord.CenterX - dx) < Math.Abs(amountWord.CenterX - wx)
                    : !Regex.IsMatch(particulars, @"charge|^mbank/|to |withdraw", RegexOptions.IgnoreCase);
                if (previousBalance is not null)
                    warnings.Add($"Balance did not follow on {date:dd-MMM-yyyy} ({particulars}); the column position was used.");
            }
            previousBalance = balance;
            txns.Add(new ParsedBankTransaction(date, particulars, isDeposit ? 0 : amount, isDeposit ? amount : 0, balance,
                Classify(particulars, isDeposit), Reference(particulars)));
        }

        if (txns.Count == 0)
            throw new BankStatementFormatException(
                "No transactions were found. Upload the bank's e-statement PDF with Date, Particulars, Withdrawals, Deposits and Balance columns.");
        if (opening is { } o && closing is { } c && o + txns.Sum(t => t.Deposit) - txns.Sum(t => t.Withdrawal) != c)
            warnings.Add("Opening balance plus deposits minus withdrawals does not equal the closing balance; some rows may not have been read.");
        from ??= txns.Min(t => t.Date);
        to ??= txns.Max(t => t.Date);
        return new ParsedBankStatement(account, from, to, opening, closing, txns, warnings);
    }

    public static BankChannel Classify(string particulars, bool isDeposit)
    {
        var p = particulars.ToUpperInvariant();
        if (p.Contains("CHARGE") || p.Contains("CHGS") || p.Contains(" GST")) return BankChannel.Charges;
        if (p.StartsWith("UPI/") || p.Contains("/UPI")) return BankChannel.Upi;
        if (p.Contains("CASH") || p.StartsWith("BY CSH") || p.Contains("CSH DEP") || p.StartsWith("CDM")) return BankChannel.Cash;
        if (p.Contains("IMPS")) return BankChannel.Imps;
        if (p.Contains("NEFT") || p.Contains("RTGS")) return BankChannel.NeftRtgs;
        return BankChannel.Other;
    }

    private static string? Reference(string particulars)
        => RefPrefix().Match(particulars) is { Success: true } m ? m.Groups["ref"].Value
            : RefAnywhere().Match(particulars) is { Success: true } a ? a.Groups["ref"].Value : null;

    private static decimal Amount(string s) => decimal.Parse(s.Replace(",", ""), NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private static DateOnly? ParseNumericDate(string s)
        => DateOnly.TryParseExact(s, ["dd-MM-yyyy", "dd/MM/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Only the last four digits of the account number are kept.</summary>
    public static string Mask(string account) => account.Length <= 4 ? account : new string('X', account.Length - 4) + account[^4..];
}
