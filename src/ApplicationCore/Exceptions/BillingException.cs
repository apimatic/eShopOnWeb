using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>The provider refused the request; nothing was written.</summary>
    Rejected,

    /// <summary>Another request is making the same change right now.</summary>
    InProgress,

    /// <summary>A write was sent and whether it took effect is not yet known.</summary>
    OutcomeUnknown,

    /// <summary>The provider could not be reached or could not serve the request; nothing was written.</summary>
    Unavailable,

    /// <summary>The integration's credentials or catalog settings are wrong.</summary>
    Misconfigured
}

/// <summary>
/// A billing failure. The message is safe to return to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null,
        IReadOnlyList<string>? details = null)
        : base(message, innerException)
    {
        Failure = failure;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    /// <summary>The provider's reasons for refusing a request.</summary>
    public IReadOnlyList<string> Details { get; }
}
