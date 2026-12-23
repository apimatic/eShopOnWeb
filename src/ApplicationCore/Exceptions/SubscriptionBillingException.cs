using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum SubscriptionBillingError
{
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>The plan needs a stored payment method, which this application does not collect.</summary>
    PaymentMethodRequired,

    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>The billing system is unreachable, overloaded or throttling. Retrying later is safe.</summary>
    Unavailable,

    /// <summary>The integration's settings are missing or wrong.</summary>
    NotConfigured,

    /// <summary>The billing system answered in a way the integration cannot use.</summary>
    ProviderError
}

/// <summary>
/// A subscription billing operation failed. <see cref="Exception.Message"/> is safe to show to the
/// caller; provider detail is only in the inner exception and the logs.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public SubscriptionBillingError Error { get; }

    /// <summary>How long the billing system asked callers to wait, when it said so.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
