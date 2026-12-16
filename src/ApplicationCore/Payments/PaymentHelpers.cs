using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class PaymentHelpers
{
    public static decimal RoundMoney(decimal amount)
    {
        return Math.Round(amount, 2, MidpointRounding.AwayFromZero);
    }

    public static string FormatMoney(decimal amount)
    {
        return RoundMoney(amount).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string OrderMarker(int orderId)
    {
        return $"ESW-ORD-{orderId}";
    }

    public static string SanitizeCustomerId(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return "customer";
        }

        var builder = new StringBuilder(ownerId.Length);
        foreach (var c in ownerId)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('-');
            }
        }

        var prefix = builder.ToString();
        if (prefix.Length > 54)
        {
            prefix = prefix[..54];
        }

        var suffix = HashForRequestId(ownerId)[..8];
        return $"{prefix}-{suffix}";
    }

    public static string HashForRequestId(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string RefundRequestId(string captureId, string idempotencyKey)
    {
        return $"esw-refund-{captureId}-{HashForRequestId(idempotencyKey)[..32]}";
    }

    public static string RefundCustomId(int orderId, string idempotencyKey)
    {
        return $"ESW-ORD-{orderId}-R-{HashForRequestId(idempotencyKey)[..16]}";
    }

    public static PaymentProviderException ToProviderException(PayPalApiException exception, string operation)
    {
        var status = exception.StatusCode is 400 or 422 ? 422 : 502;
        if (exception.StatusCode == 404)
        {
            status = 404;
        }

        var summary = exception.IssueSummary();
        var debugId = string.IsNullOrWhiteSpace(exception.DebugId) ? string.Empty : $" (PayPal debug_id: {exception.DebugId})";
        return new PaymentProviderException($"PayPal {operation} failed: {summary}{debugId}", status);
    }

    public static bool LooksLikeExpiredOrInvalidAuthorization(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Issue} {exception.Description} {exception.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_INVALID", StringComparison.OrdinalIgnoreCase)
            || text.Contains("INVALID_AUTHORIZATION", StringComparison.OrdinalIgnoreCase);
    }

    public static bool LooksLikePayerActionRequired(PayPalApiException exception)
    {
        var text = $"{exception.ErrorName} {exception.Issue} {exception.Description} {exception.Message}";
        return text.Contains("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("3DS", StringComparison.OrdinalIgnoreCase);
    }
}
