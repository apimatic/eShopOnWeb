using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentInputParser
{
    public static string GetBuyerId(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentException(401, "Unauthenticated", "A valid bearer token with a user identity is required.");
        }

        return name;
    }

    public static bool IsAdministrator(ClaimsPrincipal user)
    {
        return user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS)
            || user.Claims.Any(c => (c.Type == ClaimTypes.Role || c.Type == "role")
                && string.Equals(c.Value, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, StringComparison.OrdinalIgnoreCase));
    }

    public static PayPalCardDetails? ResolveCard(CardInputRequest? nested, CardInputRequest? flat)
    {
        if (nested is null && flat is null)
        {
            return null;
        }

        string? Pick(Func<CardInputRequest, string?> selector)
        {
            var nestedValue = nested is null ? null : selector(nested);
            if (!string.IsNullOrWhiteSpace(nestedValue))
            {
                return nestedValue;
            }

            var flatValue = flat is null ? null : selector(flat);
            return string.IsNullOrWhiteSpace(flatValue) ? null : flatValue;
        }

        var name = Pick(x => x.Name) ?? Pick(x => x.CardholderName);
        var number = Pick(x => x.Number) ?? Pick(x => x.CardNumber);
        var expiry = Pick(x => x.Expiry) ?? Pick(x => x.Expiration);
        var securityCode = Pick(x => x.SecurityCode) ?? Pick(x => x.Cvv) ?? Pick(x => x.Cvc);
        var billing = nested?.BillingAddress ?? flat?.BillingAddress;

        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(number) ||
            string.IsNullOrWhiteSpace(expiry) ||
            string.IsNullOrWhiteSpace(securityCode))
        {
            return null;
        }

        var digits = new string(number.Where(char.IsDigit).ToArray());
        var normalizedExpiry = NormalizeExpiry(expiry);
        var normalizedCode = new string(securityCode.Where(char.IsDigit).ToArray());

        if (digits.Length < 13 || digits.Length > 19 ||
            normalizedExpiry is null ||
            normalizedCode.Length < 3 || normalizedCode.Length > 4 ||
            name.Trim().Length > 300)
        {
            throw new PaymentException(400, "InvalidCardDetails", "Card number, expiry (YYYY-MM), security code and cardholder name must be valid.");
        }

        return new PayPalCardDetails(
            name.Trim(),
            digits,
            normalizedExpiry,
            normalizedCode,
            MapBillingAddress(billing));
    }

    public static PayPalAddress? MapBillingAddress(BillingAddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }

        return new PayPalAddress(
            address.AddressLine1 ?? address.Street,
            address.AddressLine2,
            address.State,
            address.City,
            address.PostalCode ?? address.ZipCode,
            NormalizeCountry(address.CountryCode ?? address.Country));
    }

    public static string NormalizeCountry(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return "US";
        }

        var trimmed = country.Trim();
        return trimmed.Length == 2 ? trimmed.ToUpperInvariant() : trimmed;
    }

    public static string? NormalizeExpiry(string expiry)
    {
        var value = expiry.Trim();
        if (value.Length == 7 && value[4] == '-' &&
            int.TryParse(value[..4], out var yearValue) && int.TryParse(value[5..], out var monthValue) &&
            monthValue >= 1 && monthValue <= 12)
        {
            return $"{yearValue:0000}-{monthValue:00}";
        }

        var parts = value.Split('/', '-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var first) && int.TryParse(parts[1], out var second))
        {
            int month;
            int year;
            if (first >= 1 && first <= 12)
            {
                month = first;
                year = second < 100 ? 2000 + second : second;
            }
            else if (second >= 1 && second <= 12)
            {
                month = second;
                year = first < 100 ? 2000 + first : first;
            }
            else
            {
                return null;
            }

            if (year >= 1900 && year <= 9999)
            {
                return $"{year:0000}-{month:00}";
            }
        }

        return null;
    }

    public static string? Last4(string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            return null;
        }

        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }
}
