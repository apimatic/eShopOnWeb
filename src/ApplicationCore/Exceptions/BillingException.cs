using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>Another request for the same subscription is still running.</summary>
    InProgress,

    /// <summary>The billing provider refused the request.</summary>
    Rejected,

    /// <summary>The billing provider is unreachable, misconfigured or answered unusably.</summary>
    ProviderUnavailable,

    /// <summary>The billing provider is throttling or too slow; try again later.</summary>
    ProviderBusy
}

/// <summary>A billing failure whose message is safe to show to the API caller.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }
}
