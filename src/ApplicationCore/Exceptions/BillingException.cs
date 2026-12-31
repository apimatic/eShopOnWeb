using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this store offers.</summary>
    UnknownPlan,

    /// <summary>The billing provider refused the request; nothing was created.</summary>
    Rejected,

    /// <summary>Another request for the same shopper is still running.</summary>
    InProgress,

    /// <summary>A write was sent but its result could not be confirmed.</summary>
    OutcomeUnknown,

    /// <summary>The billing provider did not answer in time or is throttling.</summary>
    Busy,

    /// <summary>The billing provider cannot be used: unreachable, failing, or misconfigured.</summary>
    Unavailable
}

/// <summary>
/// A billing failure. The message is safe to show to an API caller.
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
