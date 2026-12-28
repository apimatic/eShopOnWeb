using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>A failure the caller can be told about. <see cref="StatusCode"/> is the HTTP status to answer with.</summary>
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
