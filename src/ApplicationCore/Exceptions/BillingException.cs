using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The request itself is wrong, e.g. a plan that is not on offer.</summary>
    InvalidRequest,

    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>The billing system could not be reached or is busy; trying again may work.</summary>
    Unavailable,

    /// <summary>The billing system failed, or is misconfigured on our side; the shopper cannot fix it.</summary>
    ProviderFault,

    /// <summary>A create was sent and may or may not have taken effect.</summary>
    OutcomeUnknown
}

/// <summary>A billing operation failed. The message is always safe to show to the caller.</summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
