using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure that is safe to show to the caller (no SDK type names, URLs or card data).</summary>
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
    /// <summary>PayPal correlation id, when PayPal supplied one.</summary>
    public string? DebugId { get; }
}
