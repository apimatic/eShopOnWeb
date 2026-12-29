using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure to report to the caller with a stable machine code. Never carries card data.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal's correlation id (debug_id), safe to quote to PayPal support.</summary>
    public string? DebugId { get; }
}

/// <summary>PayPal answered and refused the request (4xx).</summary>
public sealed class PayPalRejectedException : PaymentException
{
    public PayPalRejectedException(int paypalStatus, string? name, string? message, string? debugId, Exception inner)
        : base(paypalStatus == 404 ? 404 : 422, name ?? "PAYPAL_REJECTED", message ?? "PayPal rejected the request.", debugId, inner)
    {
        PayPalStatus = paypalStatus;
    }
    public int PayPalStatus { get; }
}

/// <summary>The call may or may not have reached PayPal (timeout, dropped connection, 5xx, unreadable 2xx).</summary>
public sealed class PayPalOutcomeUnknownException : PaymentException
{
    public PayPalOutcomeUnknownException(string message, Exception inner, int? paypalStatus = null, string? debugId = null)
        : base(502, "PAYPAL_OUTCOME_UNKNOWN", message, debugId, inner)
    {
        PayPalStatus = paypalStatus;
    }
    public int? PayPalStatus { get; }
}
