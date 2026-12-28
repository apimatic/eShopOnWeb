using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure presented to API callers; Message is always caller-safe (no card data, no SDK internals).</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
    /// <summary>HTTP status PayPal answered with, when it answered.</summary>
    public int? ProviderStatus { get; init; }
    public string? ProviderName { get; init; }
    public string? ProviderIssue { get; init; }
    public string? DebugId { get; init; }

    public PaymentException(int statusCode, string message, Exception? inner = null, bool outcomeUnknown = false)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}
