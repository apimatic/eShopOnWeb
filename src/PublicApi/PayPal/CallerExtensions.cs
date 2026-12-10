using System;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PaymentAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity, taken from the token only.</summary>
    public static string Caller(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new PaymentException(401, "The token carries no user name.");
}

public sealed class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Card details as received. Never persisted or logged; ToString is redacted.</summary>
public sealed class CardDetailsRequest
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public override string ToString() => "[card redacted]";

    public CardInput ToInput()
    {
        var number = new string((Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19) throw PaymentException.BadRequest("card.number must have 13 to 19 digits.");
        var expiry = NormalizeExpiry(Expiry);
        if (!string.IsNullOrEmpty(SecurityCode) && !Regex.IsMatch(SecurityCode, @"^\d{3,4}$"))
            throw PaymentException.BadRequest("card.securityCode must have 3 or 4 digits.");

        var b = BillingAddress;
        return new CardInput
        {
            Name = Name,
            Number = number,
            Expiry = expiry,
            SecurityCode = SecurityCode,
            BillingAddress = new BillingAddressInput
            {
                AddressLine1 = b?.AddressLine1,
                AddressLine2 = b?.AddressLine2,
                City = b?.City,
                State = b?.State,
                PostalCode = b?.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(b?.CountryCode) ? "US" : b!.CountryCode!.Trim().ToUpperInvariant()
            }
        };
    }

    private static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        var m = Regex.Match(s, @"^(?<y>\d{4})-(?<m>\d{1,2})$");
        string year, month;
        if (m.Success) { year = m.Groups["y"].Value; month = m.Groups["m"].Value; }
        else if ((m = Regex.Match(s, @"^(?<m>\d{1,2})\s*/\s*(?<y>\d{2}|\d{4})$")).Success)
        {
            month = m.Groups["m"].Value;
            year = m.Groups["y"].Value.Length == 2 ? "20" + m.Groups["y"].Value : m.Groups["y"].Value;
        }
        else throw PaymentException.BadRequest("card.expiry must look like YYYY-MM or MM/YY.");

        if (!int.TryParse(month, out var mm) || mm is < 1 or > 12)
            throw PaymentException.BadRequest("card.expiry has an invalid month.");
        return $"{year}-{mm:00}";
    }
}
