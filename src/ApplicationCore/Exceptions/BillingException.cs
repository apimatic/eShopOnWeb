using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The provider refused the request for a reason the shopper can act on.</summary>
    Rejected,

    /// <summary>The provider is unreachable, too slow or throttling; trying again later may work.</summary>
    Unavailable,

    /// <summary>Our configuration or an unexpected provider answer; the shopper cannot fix it.</summary>
    ProviderError,

    /// <summary>A write was sent and may or may not have taken effect.</summary>
    OutcomeUnknown
}

/// <summary>
/// A billing provider call failed. <see cref="Exception.Message"/> is safe to show to the caller; provider detail stays on
/// the inner exception.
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
