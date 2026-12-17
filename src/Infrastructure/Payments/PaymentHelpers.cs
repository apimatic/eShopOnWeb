using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal static class MoneyHelper
{
    public static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static string Format(decimal value) => Round(value).ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static PayPalMoney ToMoney(string currency, decimal amount)
    {
        return new PayPalMoney
        {
            CurrencyCode = currency,
            Value = Format(amount)
        };
    }
}

internal static class RequestIdHelper
{
    public static string Build(string prefix, params object?[] parts)
    {
        var raw = string.Join("-", parts.Select(p => p?.ToString() ?? string.Empty));
        var candidate = $"{prefix}-{raw}";
        if (candidate.Length <= 108 && candidate.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'))
        {
            return candidate;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return $"{prefix}-{hash}";
    }
}

internal static class CardValidator
{
    public static NormalizedCard Normalize(CardDetailsInput? input)
    {
        if (input == null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var number = new string((input.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        var securityCode = new string((input.SecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length is < 3 or > 4)
        {
            throw new PaymentOperationException(400, "Card security code must contain 3 or 4 digits.");
        }

        var name = (input.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.");
        }

        var billingAddress = NormalizeAddress(input.BillingAddress);

        return new NormalizedCard(number, expiry, securityCode, name, billingAddress);
    }

    public static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException(400, "Card expiry is required (YYYY-MM).");
        }

        var value = expiry.Trim();
        if (value.Length == 7 && value[4] == '-' && int.TryParse(value[..4], out var y1) && int.TryParse(value[5..], out var m1))
        {
            if (m1 is < 1 or > 12)
            {
                throw new PaymentOperationException(400, "Card expiry month is invalid.");
            }
            return $"{y1:0000}-{m1:00}";
        }

        var parts = value.Split(new[] { '/', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var p0) && int.TryParse(parts[1], out var p1))
        {
            int month;
            int year;
            if (parts[0].Length == 4)
            {
                year = p0;
                month = p1;
            }
            else
            {
                month = p0;
                year = p1;
            }

            if (year < 100)
            {
                year += 2000;
            }

            if (month is < 1 or > 12 || year < 2000 || year > 9999)
            {
                throw new PaymentOperationException(400, "Card expiry is invalid.");
            }

            return $"{year:0000}-{month:00}";
        }

        throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM or MM/YYYY format.");
    }

    public static PayPalAddress? NormalizeAddress(BillingAddressInput? address)
    {
        if (address == null)
        {
            return null;
        }

        var country = NormalizeCountryCode(address.CountryCode);
        if (string.IsNullOrWhiteSpace(country))
        {
            throw new PaymentOperationException(400, "Billing address country code is required.");
        }

        return new PayPalAddress
        {
            AddressLine1 = NullIfWhite(address.AddressLine1),
            AddressLine2 = NullIfWhite(address.AddressLine2),
            AdminArea2 = NullIfWhite(address.City),
            AdminArea1 = NullIfWhite(address.State),
            PostalCode = NullIfWhite(address.PostalCode),
            CountryCode = country
        };
    }

    private static string? NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return null;
        }

        var trimmed = country.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "united states of america" or "usa" => "US",
            "united kingdom" or "great britain" or "uk" => "GB",
            "canada" => "CA",
            "australia" => "AU",
            "germany" => "DE",
            "france" => "FR",
            _ => trimmed.ToUpperInvariant()
        };
    }

    private static string? NullIfWhite(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record NormalizedCard(string Number, string Expiry, string SecurityCode, string Name, PayPalAddress? BillingAddress);
