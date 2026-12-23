using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>Billing settings are missing or invalid.</summary>
    NotConfigured,
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,
    /// <summary>The plan needs a stored payment method, which the store does not collect.</summary>
    PaymentMethodRequired,
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,
    /// <summary>The request conflicts with existing billing records.</summary>
    Conflict,
    /// <summary>The billing system is throttling requests.</summary>
    RateLimited,
    /// <summary>The billing system could not be reached or failed; a write may or may not have happened.</summary>
    Unavailable,
    /// <summary>The billing system answered in a way that indicates an integration or account problem.</summary>
    ProviderError
}

/// <summary>
/// A billing failure. <see cref="Exception.Message"/> is always safe to show to API callers.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        RetryAfter = retryAfter;
    }

    public BillingErrorKind Kind { get; }

    public TimeSpan? RetryAfter { get; }
}
