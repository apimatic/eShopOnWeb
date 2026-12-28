using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>An application-level failure with a caller-safe message and an explicit HTTP status.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? DebugId { get; }
    public bool OutcomeUnknown { get; init; }
    public int ProviderStatus { get; init; }

    public PaymentException(int statusCode, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        DebugId = debugId;
    }
}
