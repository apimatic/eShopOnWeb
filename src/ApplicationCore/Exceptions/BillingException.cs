using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A subscription-billing failure. <see cref="Exception.Message"/> is always safe to show to the caller;
/// provider details stay in the logs and in <see cref="Exception.InnerException"/>.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public BillingErrorKind Kind { get; }
}

public enum BillingErrorKind
{
    /// <summary>The request is incomplete or malformed.</summary>
    InvalidRequest,

    /// <summary>The requested plan is not one this application offers.</summary>
    PlanNotFound,

    /// <summary>The plan cannot be subscribed to without a payment method, which this flow does not collect.</summary>
    PaymentMethodRequired,

    /// <summary>The provider refused the data that was sent.</summary>
    Rejected,

    /// <summary>The provider refused our credentials or configuration, or gave an unusable answer.</summary>
    ProviderError,

    /// <summary>The provider could not be reached or is throttling.</summary>
    Unavailable,

    /// <summary>A write was sent, but whether the provider applied it is not known.</summary>
    OutcomeUnknown
}
