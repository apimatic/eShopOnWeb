using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PaymentHelpers
{
    public static string Fmt(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal Cents(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    public static decimal? ParseMoney(Money? m)
        => m?.Value != null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static decimal? ParseMoney(string? value)
        => value != null && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static DateTimeOffset? ParseTime(string? s)
        => s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    public static string Hash(string value, int length = 24)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..length];

    /// <summary>Stable, opaque, PayPal-acceptable id for a shopper (not the raw username/email).</summary>
    public static string MerchantCustomerId(string buyerId) => "esw" + Hash("buyer:" + buyerId, 24);

    public static string OrderCustomId(int orderId) => $"esw-order-{orderId}";

    public static OrderState Display(OrderPayment p) => p.State;

    /// <summary>Normalises YYYY-MM, MM/YY, MM/YYYY into YYYY-MM; null when not understood.</summary>
    public static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry)) return null;
        var s = expiry.Trim();
        var m = Regex.Match(s, @"^(\d{4})-(\d{1,2})$");
        if (m.Success) return Build(m.Groups[1].Value, m.Groups[2].Value);
        m = Regex.Match(s, @"^(\d{1,2})\s*/\s*(\d{4})$");
        if (m.Success) return Build(m.Groups[2].Value, m.Groups[1].Value);
        m = Regex.Match(s, @"^(\d{1,2})\s*/\s*(\d{2})$");
        if (m.Success) return Build("20" + m.Groups[2].Value, m.Groups[1].Value);
        return null;

        static string? Build(string year, string month)
        {
            if (!int.TryParse(month, out var mo) || mo < 1 || mo > 12) return null;
            return $"{year}-{mo:00}";
        }
    }

    public static string Digits(string? s) => s == null ? "" : Regex.Replace(s, @"[\s-]", "");

    public static string Describe(string? brand, string? last4, string? expiry)
    {
        var b = string.IsNullOrWhiteSpace(brand) ? "Card" : brand!;
        var d = $"{b} ending {last4}";
        return string.IsNullOrWhiteSpace(expiry) ? d : $"{d} (exp {expiry})";
    }

    /// <summary>Translates a PayPal failure into the status/message the API caller should see.</summary>
    public static PaymentException ToPaymentException(PayPalFailure f, string action)
    {
        if (f.OutcomeUnknown)
            return new PaymentException(504, "OUTCOME_UNKNOWN",
                $"The outcome of {action} could not be confirmed with PayPal. Repeat the same request: it is idempotent and will return the result.",
                f.DebugId, f);

        return f.Status switch
        {
            401 or 403 => new PaymentException(502, "PAYPAL_UNAVAILABLE", "The payment provider is currently unavailable.", f.DebugId, f),
            429 => new PaymentException(503, "PAYPAL_THROTTLED", "The payment provider is busy; try again shortly.", f.DebugId, f),
            400 or 422 => new PaymentException(422, "PAYPAL_REJECTED", $"PayPal rejected {action}: {f.Describe()}", f.DebugId, f),
            404 => new PaymentException(409, "PAYPAL_NOT_FOUND", $"PayPal does not know the object needed for {action}: {f.Describe()}", f.DebugId, f),
            409 => new PaymentException(409, "PAYPAL_CONFLICT", $"PayPal could not {action} in the current state: {f.Describe()}", f.DebugId, f),
            _ => new PaymentException(502, "PAYPAL_ERROR", $"The payment provider failed while trying to {action}.", f.DebugId, f),
        };
    }
}
