using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thrown for domain-level validation failures in the subscription billing flow
/// (e.g. an unknown plan handle, a plan that is not part of the configured product
/// family, or a caller without a usable email address). Carries the HTTP status the
/// API should surface to the caller.
/// </summary>
public class SubscriptionBillingException : Exception
{
    /// <summary>The HTTP status code the API layer should return for this failure.</summary>
    public int StatusCode { get; }

    public SubscriptionBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}