using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class CardNormalizer
{
    private static readonly Regex NonDigits = new(@"[^0-9]", RegexOptions.Compiled);

    public static CardDetails NormalizeAndValidate(CardDetails? input, string? fallbackName = null)
    {
        if (input == null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var number = NonDigits.Replace(input.Number ?? string.Empty, string.Empty);
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(input.Expiry);
        if (expiry == null)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_EXPIRY", "Card expiry must be a future date in YYYY-MM or MM/YY format.");
        }

        var securityCode = NonDigits.Replace(input.SecurityCode ?? string.Empty, string.Empty);
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_SECURITY_CODE", "Card security code must contain 3 or 4 digits.");
        }

        var name = (input.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            var fallback = string.IsNullOrWhiteSpace(fallbackName) ? "eShop Shopper" : fallbackName!.Trim();
            if (fallback.Contains('@'))
            {
                fallback = fallback.Split('@')[0];
            }
            fallback = Regex.Replace(fallback, "[^A-Za-z ]", " ").Trim();
            name = string.IsNullOrWhiteSpace(fallback) ? "eShop Shopper" : fallback;
        }
        if (name.Length > 300)
        {
            name = name[..300];
        }

        var address = input.BillingAddress ?? new CardBillingAddress();
        var countryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode!.Trim().ToUpperInvariant();
        if (countryCode.Length != 2)
        {
            throw new PaymentOperationException(400, "INVALID_BILLING_ADDRESS", "Billing address countryCode must be a 2-letter ISO country code.");
        }

        var normalizedAddress = new CardBillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? "123 Main St" : address.AddressLine1!.Trim(),
            AddressLine2 = string.IsNullOrWhiteSpace(address.AddressLine2) ? null : address.AddressLine2!.Trim(),
            City = string.IsNullOrWhiteSpace(address.City) ? "San Jose" : address.City!.Trim(),
            State = string.IsNullOrWhiteSpace(address.State) ? "CA" : address.State!.Trim(),
            PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? "95131" : address.PostalCode!.Trim(),
            CountryCode = countryCode
        };

        return new CardDetails
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = normalizedAddress
        };
    }

    public static string? NormalizeExpiry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        int year;
        int month;

        if (Regex.IsMatch(value, @"^\d{4}-\d{1,2}$"))
        {
            var parts = value.Split('-');
            year = int.Parse(parts[0], CultureInfo.InvariantCulture);
            month = int.Parse(parts[1], CultureInfo.InvariantCulture);
        }
        else if (Regex.IsMatch(value, @"^\d{1,2}/\d{2,4}$"))
        {
            var parts = value.Split('/');
            month = int.Parse(parts[0], CultureInfo.InvariantCulture);
            year = int.Parse(parts[1], CultureInfo.InvariantCulture);
            if (parts[1].Length == 2)
            {
                year += 2000;
            }
        }
        else if (Regex.IsMatch(value, @"^\d{2}-\d{4}$"))
        {
            var parts = value.Split('-');
            month = int.Parse(parts[0], CultureInfo.InvariantCulture);
            year = int.Parse(parts[1], CultureInfo.InvariantCulture);
        }
        else
        {
            return null;
        }

        if (month < 1 || month > 12 || year < 2000 || year > 2100)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var endOfMonth = new DateTimeOffset(year, month, DateTime.DaysInMonth(year, month), 23, 59, 59, TimeSpan.Zero);
        if (endOfMonth < now)
        {
            return null;
        }

        return $"{year:D4}-{month:D2}";
    }

    public static string FormatAmount(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static decimal RoundMoney(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    }

    public static string Last4(string number)
    {
        return number.Length <= 4 ? number : number[^4..];
    }
}
