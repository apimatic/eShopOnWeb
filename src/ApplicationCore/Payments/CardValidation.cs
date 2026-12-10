using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>Input checks on card details before they are sent to PayPal. Messages never echo the card data.</summary>
public static class CardValidation
{
    private static readonly Regex NumberPattern = new("^[0-9]{13,19}$", RegexOptions.Compiled);
    private static readonly Regex ExpiryPattern = new("^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly Regex SecurityCodePattern = new("^[0-9]{3,4}$", RegexOptions.Compiled);
    private static readonly Regex CountryPattern = new("^[A-Z]{2}$", RegexOptions.Compiled);

    public static void Validate(CardDetails card, DateTimeOffset now)
    {
        if (!NumberPattern.IsMatch(card.Number) || !PassesLuhn(card.Number))
            throw new PaymentValidationException("card.number must be a valid card number of 13-19 digits (no spaces).");
        if (!ExpiryPattern.IsMatch(card.Expiry))
            throw new PaymentValidationException("card.expiry must be in YYYY-MM format.");
        var expiry = DateTime.ParseExact(card.Expiry, "yyyy-MM", CultureInfo.InvariantCulture);
        if (expiry.AddMonths(1) <= now.UtcDateTime)
            throw new PaymentValidationException("The card has expired.");
        if (!SecurityCodePattern.IsMatch(card.SecurityCode))
            throw new PaymentValidationException("card.securityCode must be 3 or 4 digits.");
        if (card.Name is { Length: > 300 })
            throw new PaymentValidationException("card.name must be at most 300 characters.");
        if (card.BillingAddress is { } address && !CountryPattern.IsMatch(address.CountryCode ?? string.Empty))
            throw new PaymentValidationException("card.billingAddress.countryCode must be a two-letter ISO country code (e.g. US).");
    }

    private static bool PassesLuhn(string digits)
    {
        var sum = 0;
        var doubleIt = false;
        foreach (var c in digits.Reverse())
        {
            var d = c - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            doubleIt = !doubleIt;
        }
        return sum % 10 == 0;
    }
}
