using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure already translated for callers: carries the HTTP status to answer with and a
/// caller-safe message. Never wraps card data or SDK type names into the message.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int status, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        DebugId = debugId;
    }

    public int Status { get; }

    /// <summary>PayPal's correlation id for support / logs, when PayPal supplied one.</summary>
    public string? DebugId { get; }
}
