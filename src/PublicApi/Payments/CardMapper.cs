using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class CardMapper
{
    /// <summary>Validates the card and returns normalized (digits-only number, YYYY-MM expiry). Never echoes values.</summary>
    public static (string Number, string Expiry) Validate(CardInput? card)
    {
        if (card is null) throw PaymentException.Invalid("Card details are required.");
        var number = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw PaymentException.Invalid("Card number is invalid.");
        if (string.IsNullOrWhiteSpace(card.SecurityCode) || card.SecurityCode.Length is < 3 or > 4 || !card.SecurityCode.All(char.IsDigit))
            throw PaymentException.Invalid("Card security code is invalid.");
        var expiry = NormalizeExpiry(card.Expiry);
        if (card.BillingAddress is { } b && string.IsNullOrWhiteSpace(b.CountryCode))
            throw PaymentException.Invalid("billingAddress.countryCode is required when a billing address is given.");
        return (number, expiry);
    }

    public static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        int year, month;
        try
        {
            if (s.Length == 7 && s[4] == '-') { year = int.Parse(s[..4]); month = int.Parse(s[5..]); }
            else if (s.Contains('/'))
            {
                var parts = s.Split('/');
                month = int.Parse(parts[0]);
                year = int.Parse(parts[1]);
                if (year < 100) year += 2000;
            }
            else throw new FormatException();
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException)
        {
            throw PaymentException.Invalid("Card expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        }
        if (month is < 1 or > 12 || year < 2000 || year > 2100) throw PaymentException.Invalid("Card expiry is invalid.");
        return $"{year:D4}-{month:D2}";
    }

    public static Address? Billing(BillingAddressInput? b) => b is null ? null : new Address
    {
        AddressLine1 = b.AddressLine1,
        AddressLine2 = b.AddressLine2,
        AdminArea2 = b.City,
        AdminArea1 = b.State,
        PostalCode = b.PostalCode,
        CountryCode = b.CountryCode!.Trim().ToUpperInvariant()
    };

    /// <summary>Deterministic keyed digest of the card, used only to derive PayPal request ids. Computed in memory, never stored or logged.</summary>
    public static string Fingerprint(string secret, string scope, string number, string expiry)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var bytes = h.ComputeHash(Encoding.UTF8.GetBytes($"{scope}|{number}|{expiry}"));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    public static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }
}
