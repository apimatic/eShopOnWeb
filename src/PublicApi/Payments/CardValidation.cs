using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CardValidation
{
    /// <summary>Validates the shopper's card input and returns the in-memory form handed to PayPal.</summary>
    public static CardInput Validate(CardDto? dto)
    {
        if (dto is null) throw PaymentException.Invalid("Card details are required.");

        var number = new string((dto.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw PaymentException.Invalid("card.number must have 12-19 digits.");

        var cvc = (dto.SecurityCode ?? "").Trim();
        if (!Regex.IsMatch(cvc, @"^\d{3,4}$")) throw PaymentException.Invalid("card.securityCode must be 3 or 4 digits.");

        var expiry = NormalizeExpiry(dto.Expiry);

        var country = (dto.BillingAddress?.CountryCode ?? "").Trim().ToUpperInvariant();
        if (!Regex.IsMatch(country, @"^[A-Z]{2}$")) throw PaymentException.Invalid("card.billingAddress.countryCode must be a 2-letter country code.");

        return new CardInput
        {
            Name = string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name.Trim(),
            Number = number,
            Expiry = expiry,
            SecurityCode = cvc,
            CountryCode = country,
            PostalCode = dto.BillingAddress?.PostalCode,
            AddressLine1 = dto.BillingAddress?.AddressLine1,
            AddressLine2 = dto.BillingAddress?.AddressLine2,
            AdminArea1 = dto.BillingAddress?.AdminArea1,
            AdminArea2 = dto.BillingAddress?.AdminArea2,
        };
    }

    private static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        int year, month;
        var m = Regex.Match(s, @"^(\d{4})-(\d{2})$");
        if (m.Success) { year = int.Parse(m.Groups[1].Value); month = int.Parse(m.Groups[2].Value); }
        else if ((m = Regex.Match(s, @"^(\d{2})\s*/\s*(\d{2}|\d{4})$")).Success)
        {
            month = int.Parse(m.Groups[1].Value);
            year = int.Parse(m.Groups[2].Value);
            if (year < 100) year += 2000;
        }
        else throw PaymentException.Invalid("card.expiry must be YYYY-MM, MM/YY or MM/YYYY.");

        if (month is < 1 or > 12) throw PaymentException.Invalid("card.expiry month is invalid.");
        return $"{year:D4}-{month:D2}";
    }
}
