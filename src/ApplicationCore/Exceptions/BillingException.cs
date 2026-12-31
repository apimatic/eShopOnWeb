using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this store offers.</summary>
    InvalidPlan,

    /// <summary>The billing system refused the request; nothing was changed.</summary>
    Rejected,

    /// <summary>Another subscribe request for the same shopper has not finished.</summary>
    InProgress,

    /// <summary>The billing system could not be reached in time or is throttling; safe to try again.</summary>
    Unavailable,

    /// <summary>The billing system, or our configuration of it, is at fault.</summary>
    ProviderError,

    /// <summary>A write was sent and it is not known whether it took effect.</summary>
    OutcomeUnknown
}

/// <summary>
/// The single failure type that leaves the billing integration. <see cref="Exception.Message"/> is always
/// safe to show to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }

    /// <summary>The billing system's own validation messages, when it refused a request.</summary>
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}
