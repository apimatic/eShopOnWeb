using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>The same request is already being processed.</summary>
    Conflict,

    /// <summary>The billing system is throttling us; the request was not processed.</summary>
    RateLimited,

    /// <summary>The billing system could not be reached or failed. The outcome of a write may be unknown.</summary>
    Unavailable,

    /// <summary>Billing is not configured, or is configured wrongly.</summary>
    Misconfigured
}

/// <summary>
/// A failure of the subscription billing capability. The message is safe to show to API callers.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public BillingError Error { get; }
}
