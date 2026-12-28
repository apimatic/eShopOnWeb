using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>A failure that is reported to the API caller with a caller-safe message.</summary>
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
    /// <summary>Stable machine-readable reason (e.g. ORDER_NOT_FOUND, AUTHORIZATION_NOT_RENEWABLE).</summary>
    public string Code { get; }
    /// <summary>PayPal correlation id, when PayPal supplied one.</summary>
    public string? DebugId { get; }
}
