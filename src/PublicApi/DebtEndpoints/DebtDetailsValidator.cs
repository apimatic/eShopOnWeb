using System.Text.RegularExpressions;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using SpinwheelApi.Models;
using State = SpinwheelApi.Models.Enums.State;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Account details checked for shape and ready to send to Spinwheel.</summary>
public sealed record ValidatedDetails(string? AccountNumber, Address? BillingAddress, CardExpiry? CardExpiry);

/// <summary>Checks the details a shopper gives against what Spinwheel accepts for each kind of debt.</summary>
public static partial class DebtDetailsValidator
{
    private const int MaxAccountNumberLength = 64;

    /// <summary>Checks the shape of each detail given. Throws 400 with the reason when one is malformed.</summary>
    public static ValidatedDetails Validate(DebtDetailsDto? details)
    {
        if (details is null || (details.AccountNumber is null && details.BillingAddress is null && details.CardExpiry is null))
        {
            throw BadRequest($"Give at least one of {DetailNames.AccountNumber}, {DetailNames.BillingAddress} or {DetailNames.CardExpiry}.");
        }

        string? accountNumber = null;
        if (details.AccountNumber is not null)
        {
            accountNumber = details.AccountNumber.Trim();
            if (accountNumber.Length == 0 || accountNumber.Length > MaxAccountNumberLength || !AccountNumberPattern().IsMatch(accountNumber))
            {
                throw BadRequest($"{DetailNames.AccountNumber} must be 1 to {MaxAccountNumberLength} letters, digits or dashes.");
            }
        }

        CardExpiry? expiry = null;
        if (details.CardExpiry is not null)
        {
            var match = CardExpiryPattern().Match(details.CardExpiry.Trim());
            if (!match.Success)
            {
                throw BadRequest($"{DetailNames.CardExpiry} must be MM/YYYY, for example 07/2029.");
            }
            expiry = new CardExpiry(match.Groups["month"].Value, match.Groups["year"].Value);
        }

        Address? address = null;
        if (details.BillingAddress is { } given)
        {
            var line1 = given.Line1?.Trim();
            var city = given.City?.Trim();
            var stateCode = given.State?.Trim().ToUpperInvariant();
            var zip = given.Zip?.Trim();
            if (string.IsNullOrEmpty(line1) || string.IsNullOrEmpty(city) || string.IsNullOrEmpty(stateCode) || string.IsNullOrEmpty(zip))
            {
                throw BadRequest($"{DetailNames.BillingAddress} needs line1, city, state and zip.");
            }
            if (!State.TryGetKnownValue(stateCode, out var state) || state is null)
            {
                throw BadRequest($"{DetailNames.BillingAddress}.state must be a two-letter US state code.");
            }
            var zipMatch = ZipPattern().Match(zip);
            if (!zipMatch.Success)
            {
                throw BadRequest($"{DetailNames.BillingAddress}.zip must be a five-digit ZIP code, optionally followed by -1234.");
            }
            var line2 = given.Line2?.Trim();
            address = new Address
            {
                AddressLine1 = line1,
                AddressLine2 = string.IsNullOrEmpty(line2) ? null : line2,
                City = city,
                State = state,
                Zip = zipMatch.Groups["zip"].Value,
                ZipExtension = zipMatch.Groups["ext"].Success ? zipMatch.Groups["ext"].Value : null,
            };
        }

        return new ValidatedDetails(accountNumber, address, expiry);
    }

    /// <summary>
    /// Checks that Spinwheel takes these details for this kind of debt. Returns the reason when it does not.
    /// </summary>
    public static string? Unsupported(DebtKind kind, ValidatedDetails details)
    {
        switch (kind)
        {
            case DebtKind.CreditCard:
                if (details.BillingAddress is not null)
                {
                    return $"A credit card takes only {DetailNames.AccountNumber} and {DetailNames.CardExpiry}; a billing address cannot be saved for it.";
                }
                if (details.AccountNumber is not null && !CardNumberPattern().IsMatch(details.AccountNumber))
                {
                    return $"A credit card's {DetailNames.AccountNumber} must be the card number: at least 6 digits, digits only.";
                }
                return null;
            case DebtKind.StudentLoan:
                return details.CardExpiry is not null
                    ? $"A student loan takes only {DetailNames.AccountNumber} and {DetailNames.BillingAddress}; a card expiry cannot be saved for it."
                    : null;
            default:
                return details.BillingAddress is not null || details.CardExpiry is not null
                    ? $"A debt of type {kind.ToApiName()} takes only {DetailNames.AccountNumber}."
                    : null;
        }
    }

    private static DebtManagerException BadRequest(string reason) => new(400, reason);

    [GeneratedRegex(@"^[A-Za-z0-9-]+$")]
    private static partial Regex AccountNumberPattern();

    [GeneratedRegex(@"^\d{6,19}$")]
    private static partial Regex CardNumberPattern();

    [GeneratedRegex(@"^(?<month>0[1-9]|1[0-2])/(?<year>\d{4})$")]
    private static partial Regex CardExpiryPattern();

    [GeneratedRegex(@"^(?<zip>\d{5})(-(?<ext>\d{4}))?$")]
    private static partial Regex ZipPattern();
}
