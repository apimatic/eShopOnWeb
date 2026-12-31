using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The caller's request is incomplete or malformed.</summary>
    InvalidRequest,
    /// <summary>The requested plan is not one this shop offers.</summary>
    PlanNotFound,
    /// <summary>Another request for the same shopper and plan is still running.</summary>
    AlreadyInProgress,
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,
    /// <summary>The billing system is unreachable, misconfigured or answering nonsense.</summary>
    Unavailable,
    /// <summary>The billing system is throttling this application.</summary>
    RateLimited,
    /// <summary>The billing system did not answer in time.</summary>
    Timeout,
    /// <summary>A write may or may not have been applied, and could not be confirmed yet.</summary>
    OutcomeUnknown
}

/// <summary>
/// The one failure type that leaves the billing boundary. <see cref="Exception.Message"/> and
/// <see cref="Details"/> are safe to show to a caller; the cause is only on the inner exception.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null,
        IReadOnlyList<string>? details = null) : base(message, innerException)
    {
        Failure = failure;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }
    public IReadOnlyList<string> Details { get; }
}
