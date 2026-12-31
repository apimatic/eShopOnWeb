using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing system could not be reached or refused us. Nothing was changed.</summary>
    Unavailable,

    /// <summary>The billing system rejected the request. Nothing was changed.</summary>
    Rejected,

    /// <summary>A write was sent and we could not learn whether it was applied.</summary>
    OutcomeUnknown
}

/// <summary>
/// A failure talking to the billing system. The message is safe to show to API callers.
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
