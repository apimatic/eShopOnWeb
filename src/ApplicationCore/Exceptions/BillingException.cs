using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The signed-in user has no account (any more).</summary>
    UnknownShopper,

    /// <summary>The caller's request is incomplete.</summary>
    InvalidRequest,

    /// <summary>The requested plan is not one this shop offers.</summary>
    PlanNotFound,

    /// <summary>The provider understood the request and refused it.</summary>
    Rejected,

    /// <summary>Our credentials or catalog settings are wrong, or the provider answered with something unusable.</summary>
    ProviderFault,

    /// <summary>The provider is unreachable, overloaded or throttling us.</summary>
    Unavailable,

    /// <summary>The provider did not answer in the time allowed.</summary>
    TimedOut
}

/// <summary>A billing operation failed. <see cref="Exception.Message"/> is always safe to show to the caller.</summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
