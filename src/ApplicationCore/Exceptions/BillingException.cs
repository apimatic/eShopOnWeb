using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this store offers.</summary>
    UnknownPlan,

    /// <summary>The authenticated name does not belong to a user.</summary>
    UnknownShopper,

    /// <summary>The provider refused the request; nothing was changed.</summary>
    Rejected,

    /// <summary>The same request is already being processed.</summary>
    InProgress,

    /// <summary>A write may or may not have happened and could not be confirmed.</summary>
    OutcomeUnknown,

    /// <summary>The provider could not be used; nothing was changed.</summary>
    Unavailable,

    /// <summary>The provider did not answer within the time allowed for the request.</summary>
    TimedOut
}

/// <summary>
/// A failed billing operation. The message is safe to return to API callers.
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
