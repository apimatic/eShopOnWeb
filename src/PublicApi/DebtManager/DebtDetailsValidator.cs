using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>
/// Checks a shopper's account details before anything is sent to Spinwheel. The SDK enforces none of the
/// constraints its models document, so they are checked here and refused with a reason.
/// </summary>
public static class DebtDetailsValidator
{
    private const int MaxAddressPart = 50;
    private const int MaxAccountNumber = 50;
    private static readonly Regex Expiry = new(@"^(0[1-9]|1[0-2])/(\d{4})$", RegexOptions.CultureInvariant);
    private static readonly Regex Zip = new(@"^(\d{5})(?:-(\d{4}))?$", RegexOptions.CultureInvariant);

    /// <summary>Validates the formats of the details, independent of the debt they are for.</summary>
    public static ValidationResult Parse(DebtDetailsInput? input)
    {
        if (input is null || (input.AccountNumber is null && input.BillingAddress is null && input.CardExpiry is null))
        {
            return ValidationResult.Fail("Send at least one of accountNumber, billingAddress or cardExpiry.");
        }

        string? accountNumber = null;
        if (input.AccountNumber is not null)
        {
            accountNumber = new string(input.AccountNumber.Where(c => c != ' ' && c != '-').ToArray());
            if (accountNumber.Length == 0)
                return ValidationResult.Fail("accountNumber is empty.");
            if (accountNumber.Length > MaxAccountNumber)
                return ValidationResult.Fail($"accountNumber is longer than {MaxAccountNumber} characters.");
            if (!accountNumber.All(char.IsLetterOrDigit))
                return ValidationResult.Fail("accountNumber may contain only letters and digits.");
        }

        CardExpiry? expiry = null;
        if (input.CardExpiry is not null)
        {
            var match = Expiry.Match(input.CardExpiry.Trim());
            if (!match.Success)
                return ValidationResult.Fail("cardExpiry must be MM/YYYY, for example 07/2028.");
            expiry = new CardExpiry(match.Groups[1].Value, match.Groups[2].Value);
        }

        BillingAddressDetails? address = null;
        if (input.BillingAddress is { } a)
        {
            var line1 = a.Line1?.Trim();
            var line2 = string.IsNullOrWhiteSpace(a.Line2) ? null : a.Line2.Trim();
            var city = a.City?.Trim();
            if (string.IsNullOrEmpty(line1)) return ValidationResult.Fail("billingAddress.line1 is required.");
            if (string.IsNullOrEmpty(city)) return ValidationResult.Fail("billingAddress.city is required.");
            if (line1.Length > MaxAddressPart || (line2?.Length ?? 0) > MaxAddressPart || city.Length > MaxAddressPart)
                return ValidationResult.Fail($"billingAddress lines and city are limited to {MaxAddressPart} characters.");
            if (!State.TryGetKnownValue(a.State?.Trim().ToUpperInvariant(), out var state) || state is null)
                return ValidationResult.Fail("billingAddress.state must be a two-letter US state code.");
            var zip = Zip.Match(a.Zip?.Trim() ?? string.Empty);
            if (!zip.Success)
                return ValidationResult.Fail("billingAddress.zip must be 12345 or 12345-6789.");
            address = new BillingAddressDetails(line1, line2, city, state, zip.Groups[1].Value,
                zip.Groups[2].Success ? zip.Groups[2].Value : null);
        }

        return ValidationResult.Ok(new DebtDetails(accountNumber, address, expiry));
    }

    /// <summary>Checks the details are ones Spinwheel takes for this kind of debt.</summary>
    public static string? CheckFitsDebt(DebtDetails details, DebtKind kind)
    {
        var refused = details.FieldNames().Where(f => !kind.AcceptedDetails().Contains(f)).ToList();
        if (refused.Count > 0)
        {
            return $"A {kind.ToApiName()} debt does not take {string.Join(" or ", refused)}; "
                   + $"it takes {string.Join(", ", kind.AcceptedDetails())}.";
        }
        if (kind == DebtKind.CreditCard && details.AccountNumber is { } number
            && (number.Length < 6 || !number.All(char.IsAsciiDigit)))
        {
            return "A credit card accountNumber must be at least 6 digits.";
        }
        return null;
    }

    public sealed record ValidationResult(DebtDetails? Details, string? Error)
    {
        public static ValidationResult Ok(DebtDetails details) => new(details, null);
        public static ValidationResult Fail(string error) => new(null, error);
    }
}
