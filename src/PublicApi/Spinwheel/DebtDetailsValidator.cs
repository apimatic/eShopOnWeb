using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public static class DebtDetailsValidator
{
    private static readonly Regex Digits = new("^[0-9]{1,34}$", RegexOptions.Compiled);
    private static readonly Regex Expiry = new("^(0[1-9]|1[0-2])/[0-9]{4}$", RegexOptions.Compiled);
    private static readonly Regex Zip = new("^[0-9]{5}$", RegexOptions.Compiled);
    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "AL","AK","AZ","AR","CA","CO","CT","DC","DE","FL","GA","HI","ID","IL","IN","IA","KS","KY","LA","ME","MD","MA",
        "MI","MN","MS","MO","MT","NE","NV","NH","NJ","NM","NY","NC","ND","OH","OK","OR","PA","RI","SC","SD","TN","TX",
        "UT","VT","VA","WA","WV","WI","WY"
    };

    /// <summary>
    /// Normalises the details in place and returns the reason they can't be saved to the debt, or null when they can.
    /// </summary>
    public static string? Validate(DebtDetails? details, DebtKind kind)
    {
        if (details == null ||
            (string.IsNullOrWhiteSpace(details.AccountNumber) && details.BillingAddress == null && string.IsNullOrWhiteSpace(details.CardExpiry)))
        {
            return "Provide at least one of accountNumber, billingAddress and cardExpiry.";
        }

        details.AccountNumber = string.IsNullOrWhiteSpace(details.AccountNumber) ? null : details.AccountNumber.Trim();
        details.CardExpiry = string.IsNullOrWhiteSpace(details.CardExpiry) ? null : details.CardExpiry.Trim();

        if (details.AccountNumber != null && !Digits.IsMatch(details.AccountNumber))
            return "accountNumber must be digits only.";

        if (details.CardExpiry != null)
        {
            if (!Expiry.IsMatch(details.CardExpiry)) return "cardExpiry must be in the form MM/YYYY.";
            if (kind != DebtKind.CreditCard) return "cardExpiry can only be saved on a credit card.";
        }

        if (details.BillingAddress != null)
        {
            var a = details.BillingAddress;
            a.Line1 = a.Line1?.Trim();
            a.Line2 = a.Line2?.Trim();
            a.City = a.City?.Trim();
            a.State = a.State?.Trim().ToUpperInvariant();
            a.Zip = a.Zip?.Trim();
            if (string.IsNullOrEmpty(a.Line1) || string.IsNullOrEmpty(a.City))
                return "billingAddress needs line1 and city.";
            if (a.Line1.Length > 50 || a.City.Length > 50 || (a.Line2?.Length ?? 0) > 50)
                return "billingAddress lines and city must be at most 50 characters.";
            if (a.State == null || !States.Contains(a.State)) return "billingAddress state must be a two-letter US state code.";
            if (a.Zip == null || !Zip.IsMatch(a.Zip)) return "billingAddress zip must be 5 digits.";
            if (kind != DebtKind.StudentLoan)
                return "A billing address can only be saved on a student loan.";
        }

        if (kind is not (DebtKind.CreditCard or DebtKind.StudentLoan) && details.AccountNumber == null)
            return "This kind of debt only accepts an accountNumber.";

        return null;
    }
}
