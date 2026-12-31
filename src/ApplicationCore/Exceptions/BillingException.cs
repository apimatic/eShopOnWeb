using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The caller's request is incomplete or malformed.</summary>
    InvalidRequest,

    /// <summary>The requested plan is not one this shop offers.</summary>
    PlanNotFound,

    /// <summary>The provider understood the request and refused it.</summary>
    Rejected,

    /// <summary>The provider, or our configuration of it, is broken. Not the caller's fault.</summary>
    ProviderFailure,

    /// <summary>Temporarily unable to serve; trying again later is reasonable.</summary>
    Unavailable,

    /// <summary>A write was sent and its result is not known.</summary>
    OutcomeUnknown
}

/// <summary>
/// Every failure of the billing integration. <see cref="Exception.Message"/> is always safe to show to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }
}
