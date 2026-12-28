using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Failure talking to PayPal, or a business-rule failure of a payment action, translated for HTTP callers.</summary>
public class PayPalException : Exception
{
    public PayPalException(string message, int? providerStatus = null, string? name = null, string? debugId = null,
        bool outcomeUnknown = false, Exception? inner = null) : base(message, inner)
    {
        ProviderStatus = providerStatus;
        ProviderName = name;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>HTTP status PayPal answered with, if it answered.</summary>
    public int? ProviderStatus { get; }
    public string? ProviderName { get; }
    public string? DebugId { get; }
    /// <summary>The connection failed after PayPal may have acted.</summary>
    public bool OutcomeUnknown { get; }
}

/// <summary>An application-level rule violation, mapped to a specific HTTP status.</summary>
public class PaymentRuleException : Exception
{
    public PaymentRuleException(int statusCode, string message) : base(message) => StatusCode = statusCode;
    public int StatusCode { get; }
}
