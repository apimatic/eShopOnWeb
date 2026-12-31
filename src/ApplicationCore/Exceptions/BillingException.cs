using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this shop offers.</summary>
    UnknownPlan,

    /// <summary>The billing system refused the request; nothing was changed.</summary>
    Rejected,

    /// <summary>Our billing settings or credentials are wrong.</summary>
    Configuration,

    /// <summary>The billing system is throttling us; nothing was changed.</summary>
    RateLimited,

    /// <summary>The billing system could not be reached or answered unusably; nothing was changed.</summary>
    Unavailable,

    /// <summary>A change was sent and we could not establish whether it was applied.</summary>
    OutcomeUnknown
}

/// <summary>
/// A billing failure. The message and <see cref="Errors"/> are safe to show to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message,
        IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    public IReadOnlyList<string> Errors { get; }
}
