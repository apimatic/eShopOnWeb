using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class CardInputValidator
{
    private static readonly Regex YearMonthRegex = new(@"^[0-9]{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly Regex MonthYearSlashRegex = new(@"^(0[1-9]|1[0-2])/([0-9]{2}|[0-9]{4})$", RegexOptions.Compiled);

    public static PayPalCardDetails NormalizeAndValidate(PayPalCardDetails? card)
    {
        if (card is null)
        {
            throw new PaymentValidationException("Card details are required.");
        }

        var name = (card.Name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 300)
        {
            throw new PaymentValidationException("Cardholder name is required and must be at most 300 characters.");
        }

        var number = new string((card.Number ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (number.Length < 13 || number.Length > 19 || !number.All(char.IsDigit))
        {
            throw new PaymentValidationException("Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (securityCode.Length < 3 || securityCode.Length > 4 || !securityCode.All(char.IsDigit))
        {
            throw new PaymentValidationException("Card security code must be 3 or 4 digits.");
        }

        var billingAddress = NormalizeBillingAddress(card.BillingAddress);

        return new PayPalCardDetails
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = billingAddress
        };
    }

    public static PayPalBillingAddress? NormalizeBillingAddress(PayPalBillingAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        var line1 = Clean(address.AddressLine1);
        var line2 = Clean(address.AddressLine2);
        var city = Clean(address.AdminArea2);
        var state = Clean(address.AdminArea1);
        var postal = Clean(address.PostalCode);
        var country = Clean(address.CountryCode);

        if (line1 is null && line2 is null && city is null && state is null && postal is null && country is null)
        {
            return null;
        }

        if (country is null)
        {
            throw new PaymentValidationException("Billing address country code is required when billing address is provided.");
        }

        if (country.Length != 2)
        {
            throw new PaymentValidationException("Billing address country code must be a two-letter ISO country code.");
        }

        return new PayPalBillingAddress
        {
            AddressLine1 = line1,
            AddressLine2 = line2,
            AdminArea2 = city,
            AdminArea1 = state,
            PostalCode = postal,
            CountryCode = country.ToUpperInvariant()
        };
    }

    public static string NormalizeExpiry(string? rawExpiry)
    {
        var expiry = (rawExpiry ?? string.Empty).Trim();
        if (YearMonthRegex.IsMatch(expiry))
        {
            EnsureNotExpired(expiry);
            return expiry;
        }

        var match = MonthYearSlashRegex.Match(expiry);
        if (match.Success)
        {
            var month = match.Groups[1].Value;
            var yearText = match.Groups[2].Value;
            var year = yearText.Length == 2
                ? 2000 + int.Parse(yearText, CultureInfo.InvariantCulture)
                : int.Parse(yearText, CultureInfo.InvariantCulture);
            var normalized = $"{year:D4}-{month}";
            EnsureNotExpired(normalized);
            return normalized;
        }

        throw new PaymentValidationException("Card expiry must be in YYYY-MM format (for example 2030-12).");
    }

    private static void EnsureNotExpired(string yearMonth)
    {
        var parts = yearMonth.Split('-');
        var year = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var month = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new PaymentValidationException("Card expiry date must be in the future.");
        }
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return value.Trim();
    }
}
