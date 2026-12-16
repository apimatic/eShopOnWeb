using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal static class PaymentHelpers
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HUF", "JPY", "TWD"
    };

    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "JOD", "KWD", "OMR", "TND"
    };

    public static int CurrencyDecimals(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency)) return 2;
        if (ZeroDecimalCurrencies.Contains(currency)) return 0;
        if (ThreeDecimalCurrencies.Contains(currency)) return 3;
        return 2;
    }

    public static decimal RoundAmount(decimal amount, string? currency)
        => decimal.Round(amount, CurrencyDecimals(currency), MidpointRounding.AwayFromZero);

    public static string FormatAmount(decimal amount, string? currency)
    {
        var decimals = CurrencyDecimals(currency);
        var rounded = decimal.Round(amount, decimals, MidpointRounding.AwayFromZero);
        return rounded.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    public static decimal ParseMoney(PayPalMoney? money, decimal fallback = 0m)
    {
        if (money is null || string.IsNullOrWhiteSpace(money.Value))
        {
            return fallback;
        }

        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }

    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    public static string OrderReference(int orderId) => $"eshop-order-{orderId}";

    public static string RefundRequestId(string captureId, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"refund-{captureId}-{hex.Substring(0, 32)}";
    }
    public static string CustomerIdFor(string buyerId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(buyerId ?? string.Empty));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return "eshop-" + hex.Substring(0, 24);
    }

    public static string NormalizeCardNumber(string? number)
        => Regex.Replace(number ?? string.Empty, @"[\s-]", string.Empty);

    public static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var match = Regex.Match(value, @"^(\d{4})-(\d{1,2})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return month is >= 1 and <= 12 ? $"{match.Groups[1].Value}-{month:00}" : string.Empty;
        }

        match = Regex.Match(value, @"^(\d{1,2})[/-](\d{4}|\d{2})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var year = match.Groups[2].Value;
            if (year.Length == 2)
            {
                year = "20" + year;
            }
            return month is >= 1 and <= 12 ? $"{year}-{month:00}" : string.Empty;
        }

        match = Regex.Match(value, @"^(\d{4})/(\d{1,2})$");
        if (match.Success)
        {
            var month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return month is >= 1 and <= 12 ? $"{match.Groups[1].Value}-{month:00}" : string.Empty;
        }

        return string.Empty;
    }

    public static void ValidateCard(CardPaymentInput card)
    {
        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new PaymentOperationException(400, "Cardholder name is required.");
        }

        var number = NormalizeCardNumber(card.Number);
        if (!Regex.IsMatch(number, @"^\d{13,19}$"))
        {
            throw new PaymentOperationException(400, "A valid card number is required.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (string.IsNullOrEmpty(expiry))
        {
            throw new PaymentOperationException(400, "Card expiry must be in YYYY-MM or MM/YYYY format.");
        }

        if (!Regex.IsMatch(card.SecurityCode ?? string.Empty, @"^\d{3,4}$"))
        {
            throw new PaymentOperationException(400, "A valid card security code is required.");
        }

        if (card.BillingAddress is null || string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode))
        {
            throw new PaymentOperationException(400, "Billing address with a country code is required.");
        }
    }

    public static PayPalBillingAddress ToPayPalBillingAddress(BillingAddressInput? address)
    {
        var input = address ?? new BillingAddressInput();
        return new PayPalBillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(input.AddressLine1) ? "123 Main St" : input.AddressLine1,
            AddressLine2 = input.AddressLine2,
            AdminArea2 = string.IsNullOrWhiteSpace(input.City) ? "City" : input.City,
            AdminArea1 = string.IsNullOrWhiteSpace(input.State) ? "CA" : input.State,
            PostalCode = string.IsNullOrWhiteSpace(input.PostalCode) ? "00000" : input.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(input.CountryCode) ? "US" : input.CountryCode
        };
    }

    public static bool IsFailedRefundStatus(string? status)
        => string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase)
           || string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
}
