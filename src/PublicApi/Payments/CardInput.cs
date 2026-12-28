using System;
using System.Linq;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>
/// Card details as received over the wire. A plain class on purpose (no record ToString that prints the card);
/// it is passed straight to PayPal and never stored or logged.
/// </summary>
public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput(redacted)";

    /// <summary>Validated, normalised copy of the card.</summary>
    public (string Name, string Number, string Expiry, string? SecurityCode, string Brand, string Last4) Normalize(bool requireSecurityCode)
    {
        var number = new string((Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19 || !Luhn(number))
            throw PaymentException.BadRequest("The card number is not valid.");

        var expiry = NormalizeExpiry();
        var code = SecurityCode ?? Cvv ?? Cvc;
        code = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        if (code is not null && (code.Length is < 3 or > 4 || !code.All(char.IsDigit)))
            throw PaymentException.BadRequest("The security code is not valid.");
        if (requireSecurityCode && code is null)
            throw PaymentException.BadRequest("The card security code is required.");

        var name = string.IsNullOrWhiteSpace(Name) ? "Card Holder" : Name.Trim();
        return (name, number, expiry, code, DetectBrand(number), number[^4..]);
    }

    public Address? ToAddress()
    {
        var a = BillingAddress;
        if (a is null || string.IsNullOrWhiteSpace(a.CountryCode)) return null;
        return new Address
        {
            AddressLine1 = a.AddressLine1,
            AddressLine2 = a.AddressLine2,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode.Trim().ToUpperInvariant(),
        };
    }

    private string NormalizeExpiry()
    {
        int month, year;
        if (ExpiryMonth is not null && ExpiryYear is not null)
        {
            month = ExpiryMonth.Value; year = ExpiryYear.Value;
        }
        else
        {
            var raw = (Expiry ?? string.Empty).Trim();
            var parts = raw.Split('-', '/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var p0) || !int.TryParse(parts[1], out var p1))
                throw PaymentException.BadRequest("The card expiry must be YYYY-MM.");
            if (parts[0].Length == 4) { year = p0; month = p1; } else { month = p0; year = p1; }
        }
        if (year < 100) year += 2000;
        if (month is < 1 or > 12 || year is < 2000 or > 2100)
            throw PaymentException.BadRequest("The card expiry must be YYYY-MM.");
        return $"{year:D4}-{month:D2}";
    }

    private static bool Luhn(string digits)
    {
        int sum = 0; bool dbl = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (dbl) { d *= 2; if (d > 9) d -= 9; }
            sum += d; dbl = !dbl;
        }
        return sum % 10 == 0;
    }

    public static string DetectBrand(string number) => number switch
    {
        _ when number.StartsWith('4') => "VISA",
        _ when number.StartsWith("34") || number.StartsWith("37") => "AMEX",
        _ when number.Length >= 2 && int.Parse(number[..2]) is >= 51 and <= 55 => "MASTERCARD",
        _ when number.StartsWith("6011") || number.StartsWith("65") => "DISCOVER",
        _ => "UNKNOWN",
    };
}
