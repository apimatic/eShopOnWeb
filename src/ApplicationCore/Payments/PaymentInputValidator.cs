using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Validates card input before it is sent anywhere. Error messages never echo the card number or security code.
/// </summary>
public static class PaymentInputValidator
{
    private static readonly Regex Digits = new("^[0-9]{13,19}$", RegexOptions.Compiled);
    private static readonly Regex Expiry = new("^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly Regex Cvc = new("^[0-9]{3,4}$", RegexOptions.Compiled);
    private static readonly Regex Country = new("^[A-Z]{2}$", RegexOptions.Compiled);

    /// <summary>Normalises a card number typed with spaces or dashes.</summary>
    public static string NormaliseNumber(string? number) =>
        new string((number ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());

    public static void Validate(CardDetails card, DateTimeOffset? now = null)
    {
        if (card is null) throw new PaymentValidationException("Card details are required.");

        if (!Digits.IsMatch(card.Number) || !PassesLuhn(card.Number))
        {
            throw new PaymentValidationException("The card number is not valid.");
        }
        if (!Expiry.IsMatch(card.Expiry))
        {
            throw new PaymentValidationException("The card expiry must be in the form YYYY-MM.");
        }
        var today = now ?? DateTimeOffset.UtcNow;
        var expiry = DateTime.ParseExact(card.Expiry, "yyyy-MM", CultureInfo.InvariantCulture);
        if (expiry.Year < today.Year || (expiry.Year == today.Year && expiry.Month < today.Month))
        {
            throw new PaymentValidationException("The card has expired.");
        }
        if (!Cvc.IsMatch(card.SecurityCode))
        {
            throw new PaymentValidationException("The card security code must be 3 or 4 digits.");
        }
        if (string.IsNullOrWhiteSpace(card.Name) || card.Name.Length > 300)
        {
            throw new PaymentValidationException("The cardholder name is required (at most 300 characters).");
        }

        var address = card.BillingAddress;
        if (address is null || string.IsNullOrWhiteSpace(address.Line1) || string.IsNullOrWhiteSpace(address.City)
            || string.IsNullOrWhiteSpace(address.PostalCode) || string.IsNullOrWhiteSpace(address.CountryCode))
        {
            throw new PaymentValidationException("A billing address with line1, city, postalCode and countryCode is required.");
        }
        if (!Country.IsMatch(address.CountryCode))
        {
            throw new PaymentValidationException("The billing address countryCode must be a two-letter ISO country code (e.g. US).");
        }
    }

    private static bool PassesLuhn(string number)
    {
        var sum = 0;
        var doubleIt = false;
        for (var i = number.Length - 1; i >= 0; i--)
        {
            var d = number[i] - '0';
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
