using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>An application-level failure with the HTTP status the caller should see.</summary>
public sealed class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }

    public PaymentException(int statusCode, string code, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public static PaymentException BadRequest(string message) => new(400, "invalid_request", message);
    public static PaymentException NotFound(string message) => new(404, "not_found", message);
    public static PaymentException Conflict(string message) => new(409, "conflict", message);

    /// <summary>Maps a PayPal refusal to the status a caller can act on (never leaks provider internals beyond name/debug id).</summary>
    public static PaymentException FromPayPal(PayPalException ex, string? prefix = null)
    {
        var status = ex.PayPalStatus switch
        {
            400 or 422 => 422,
            409 => 409,
            _ => 502,
        };
        var msg = prefix is null ? ex.Message : $"{prefix} {ex.Message}";
        return new PaymentException(status, ex.PayPalName?.ToLowerInvariant() ?? "paypal_error", msg, ex.DebugId, ex);
    }

    public static PaymentException PayerActionRequired() =>
        new(422, "payer_action_required",
            "PayPal requires the shopper to approve this card in a browser (payer action). This integration does not support an approval round-trip; the payment was not made.");
}

internal static class StoreClaims
{
    /// <summary>True when the exception is the store refusing a duplicate primary key.</summary>
    public static bool IsDuplicate(Exception ex) =>
        ex is DbUpdateException or InvalidOperationException or ArgumentException;
}

internal static class OwnerHelper
{
    public static string RequireUser(string? userName) =>
        string.IsNullOrWhiteSpace(userName) ? throw new PaymentException(401, "unauthorized", "The token carries no user name.") : userName;
}

internal static class CardValidator
{
    public static void Validate(CardInput? card)
    {
        if (card is null)
        {
            throw PaymentException.BadRequest("Card details are required.");
        }

        var digits = (card.Number ?? string.Empty).Where(char.IsDigit).Count();
        var clean = new string((card.Number ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (digits < 12 || digits > 19 || clean.Any(c => !char.IsDigit(c)))
        {
            throw PaymentException.BadRequest("Card number is invalid.");
        }

        card.Number = clean;
        var expiry = PayPalGateway.NormalizeExpiry(card.Expiry);
        if (expiry is null || expiry.Length != 7 || !DateTime.TryParseExact(expiry + "-01", "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var exp))
        {
            throw PaymentException.BadRequest("Card expiry is invalid (use YYYY-MM).");
        }

        if (exp.AddMonths(1) <= DateTime.UtcNow)
        {
            throw PaymentException.BadRequest("Card is expired.");
        }

        if (string.IsNullOrWhiteSpace(card.SecurityCode) || card.SecurityCode.Length is < 3 or > 4 || card.SecurityCode.Any(c => !char.IsDigit(c)))
        {
            throw PaymentException.BadRequest("Card security code is invalid.");
        }
    }
}
