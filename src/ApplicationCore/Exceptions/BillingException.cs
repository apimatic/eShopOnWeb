using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>The requested plan is not one that is on offer.</summary>
    UnknownPlan,

    /// <summary>The request clashes with the shopper's current subscription or an in-flight request.</summary>
    Conflict,

    /// <summary>The billing system refused the request.</summary>
    Rejected,

    /// <summary>The billing system is unreachable, failing or throttling.</summary>
    Unavailable,

    /// <summary>Our credentials or catalog settings are wrong. The caller cannot fix this.</summary>
    Misconfigured
}

/// <summary>
/// A failure of a billing operation. <see cref="Exception.Message"/> is safe to return to API callers;
/// the underlying cause is kept in <see cref="Exception.InnerException"/> for logs.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, bool outcomeUnknown = false,
        Exception? innerException = null) : base(message, innerException)
    {
        Kind = kind;
        OutcomeUnknown = outcomeUnknown;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>
    /// True when a write was sent and may or may not have taken effect.
    /// </summary>
    public bool OutcomeUnknown { get; }
}
