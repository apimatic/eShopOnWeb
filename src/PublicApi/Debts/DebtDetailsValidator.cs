using System.Text.RegularExpressions;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>Details that passed validation for one debt type, ready to send to Spinwheel.</summary>
public sealed record ValidatedDetails(string? AccountNumber, Address? BillingAddress, string? ExpiryMonth, string? ExpiryYear);

/// <summary>
/// Checks the details a shopper sent against what Spinwheel accepts for the debt's type, before anything is sent.
/// The SDK does not enforce its validation attributes, so this is the only client-side guard.
/// </summary>
public static class DebtDetailsValidator
{
    private static readonly Regex Digits = new("^[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex Expiry = new("^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);
    private static readonly Regex ZipPattern = new("^([0-9]{5})(?:-([0-9]{4}))?$", RegexOptions.Compiled);
    private const int AddressFieldMax = 50;
    private const int AccountNumberMax = 64;

    public static (ValidatedDetails? Details, string? Error) Validate(string debtType, DebtDetailsInput? input)
    {
        if (input is null
            || (string.IsNullOrWhiteSpace(input.AccountNumber) && input.BillingAddress is null && string.IsNullOrWhiteSpace(input.CardExpiry)))
        {
            return (null, "No account details were given: send accountNumber, billingAddress or cardExpiry.");
        }

        string? accountNumber = null;
        if (!string.IsNullOrWhiteSpace(input.AccountNumber))
        {
            accountNumber = input.AccountNumber.Trim();
            if (accountNumber.Length > AccountNumberMax)
                return (null, "accountNumber is too long.");
            if (debtType == DebtTypes.CreditCard)
            {
                var digits = accountNumber.Replace(" ", string.Empty).Replace("-", string.Empty);
                if (!Digits.IsMatch(digits) || digits.Length < 6)
                    return (null, "accountNumber for a credit card must be the card number: digits only, at least 6.");
                accountNumber = digits;
            }
        }

        string? month = null, year = null;
        if (!string.IsNullOrWhiteSpace(input.CardExpiry))
        {
            if (debtType != DebtTypes.CreditCard)
                return (null, $"cardExpiry can only be saved for a creditCard debt, not a {debtType} debt.");
            var match = Expiry.Match(input.CardExpiry.Trim());
            if (!match.Success)
                return (null, "cardExpiry must be MM/YYYY.");
            month = match.Groups[1].Value;
            year = match.Groups[2].Value;
        }

        Address? address = null;
        if (input.BillingAddress is { } a)
        {
            if (debtType != DebtTypes.StudentLoan)
                return (null, $"billingAddress can only be saved for a studentLoan debt, not a {debtType} debt.");
            var (built, error) = BuildAddress(a);
            if (error is not null) return (null, error);
            address = built;
        }

        return (new ValidatedDetails(accountNumber, address, month, year), null);
    }

    private static (Address? Address, string? Error) BuildAddress(BillingAddressInput a)
    {
        var line1 = a.Line1?.Trim();
        var line2 = string.IsNullOrWhiteSpace(a.Line2) ? null : a.Line2.Trim();
        var city = a.City?.Trim();
        if (string.IsNullOrEmpty(line1)) return (null, "billingAddress.line1 is required.");
        if (string.IsNullOrEmpty(city)) return (null, "billingAddress.city is required.");
        if (line1.Length > AddressFieldMax || city.Length > AddressFieldMax || (line2?.Length ?? 0) > AddressFieldMax)
            return (null, $"billingAddress lines and city must be at most {AddressFieldMax} characters.");

        var stateCode = a.State?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(stateCode) || !State.TryGetKnownValue(stateCode, out var state) || state is null)
            return (null, "billingAddress.state must be a two-letter US state code.");

        var zip = ZipPattern.Match(a.Zip?.Trim() ?? string.Empty);
        if (!zip.Success)
            return (null, "billingAddress.zip must be 12345 or 12345-6789.");

        return (new Address
        {
            AddressLine1 = line1,
            AddressLine2 = line2,
            City = city,
            State = state,
            Zip = zip.Groups[1].Value,
            ZipExtension = zip.Groups[2].Success ? zip.Groups[2].Value : null,
        }, null);
    }
}
