using System;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record ValidCard(string? Name, string Number, string Expiry, string SecurityCode);

public static class CardValidator
{
    /// <summary>Validates and normalises card input. Error messages never echo card values.</summary>
    public static ValidCard Validate(CardInput? card)
    {
        if (card is null) throw new PaymentException(PaymentErrorKind.BadRequest, "Card details are required.");
        var number = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19 || !Luhn(number))
            throw new PaymentException(PaymentErrorKind.BadRequest, "The card number is not valid.");
        var expiry = NormalizeExpiry(card.Expiry);
        var cvv = (card.SecurityCode ?? "").Trim();
        if (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit))
            throw new PaymentException(PaymentErrorKind.BadRequest, "The card security code is not valid.");
        return new ValidCard(string.IsNullOrWhiteSpace(card.Name) ? null : card.Name.Trim(), number, expiry, cvv);
    }

    public static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        int year, month;
        var ok = false; year = month = 0;
        if (s.Length == 7 && s[4] == '-') ok = int.TryParse(s[..4], out year) & int.TryParse(s[5..], out month);
        else if (s.Contains('/'))
        {
            var p = s.Split('/');
            if (p.Length == 2 && int.TryParse(p[0], out month) && int.TryParse(p[1], out year))
            { ok = true; if (year < 100) year += 2000; }
        }
        if (!ok || month is < 1 or > 12 || year < 2000)
            throw new PaymentException(PaymentErrorKind.BadRequest, "The card expiry must look like YYYY-MM or MM/YY.");
        return $"{year:0000}-{month:00}";
    }

    public static Address? ToAddress(BillingAddressInput? a) =>
        a is null || string.IsNullOrWhiteSpace(a.CountryCode) ? null : new Address
        {
            AddressLine1 = a.AddressLine1, AddressLine2 = a.AddressLine2, AdminArea1 = a.AdminArea1,
            AdminArea2 = a.AdminArea2, PostalCode = a.PostalCode, CountryCode = a.CountryCode.Trim().ToUpperInvariant()
        };

    public static string GuessBrand(string number) => number[0] switch
    {
        '4' => "VISA", '5' => "MASTERCARD", '3' => "AMEX", '6' => "DISCOVER", _ => "UNKNOWN"
    };

    private static bool Luhn(string digits)
    {
        var sum = 0; var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d; alt = !alt;
        }
        return sum % 10 == 0;
    }
}
