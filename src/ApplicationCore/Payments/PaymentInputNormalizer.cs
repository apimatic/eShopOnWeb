using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class PaymentInputNormalizer
{
    public static PayPalCardDetails NormalizeCard(PayPalCardDetails card)
    {
        if (card is null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var digits = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = new string((card.SecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "INVALID_SECURITY_CODE",
                "Card security code must contain 3 or 4 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.Name) ? "eShop Shopper" : card.Name.Trim();
        PayPalAddress? address = null;
        if (card.BillingAddress is not null)
        {
            address = card.BillingAddress;
            address.CountryCode = string.IsNullOrWhiteSpace(address.CountryCode)
                ? "US"
                : address.CountryCode.Trim().ToUpperInvariant();
        }

        return new PayPalCardDetails
        {
            Number = digits,
            Expiry = expiry,
            SecurityCode = securityCode,
            Name = name,
            BillingAddress = address
        };
    }

    public static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY", "Card expiry is required in YYYY-MM format.");
        }

        var trimmed = expiry.Trim();
        var match = Regex.Match(trimmed, @"^(?<year>\d{4})[-/](?<month>\d{1,2})$");
        if (!match.Success)
        {
            match = Regex.Match(trimmed, @"^(?<month>\d{1,2})[-/](?<year>\d{2}|\d{4})$");
        }

        if (!match.Success)
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY",
                "Card expiry must be in YYYY-MM format.");
        }

        var yearText = match.Groups["year"].Value;
        var monthText = match.Groups["month"].Value;
        if (yearText.Length == 2)
        {
            yearText = "20" + yearText;
        }

        if (!int.TryParse(yearText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(monthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) ||
            month < 1 || month > 12 || year < 1900 || year > 2999)
        {
            throw new PaymentOperationException(400, "INVALID_EXPIRY",
                "Card expiry must be a valid month in YYYY-MM format.");
        }

        return $"{year:0000}-{month:00}";
    }

    public static string? Last4(string number)
    {
        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }

    public static string? DescribeCard(string? brand, string? last4)
    {
        if (string.IsNullOrWhiteSpace(last4))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(brand)
            ? $"Card ending in {last4}"
            : $"{brand} ending in {last4}";
    }
}
