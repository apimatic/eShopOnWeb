using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this store offers.</summary>
    UnknownPlan,

    /// <summary>The provider refused the request; nothing was created.</summary>
    Rejected,

    /// <summary>Another request for the same thing is still being processed.</summary>
    InProgress,

    /// <summary>The provider could not be used; nothing was created.</summary>
    Unavailable,

    /// <summary>The provider is throttling this application; nothing was created.</summary>
    RateLimited,

    /// <summary>A read did not finish in time.</summary>
    Timeout,

    /// <summary>A write may or may not have taken effect at the provider.</summary>
    OutcomeUnknown
}

/// <summary>
/// The single failure type of the billing integration. <see cref="Exception.Message"/> is safe to
/// show to an API caller; provider and transport details stay in <see cref="Exception.InnerException"/>.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
