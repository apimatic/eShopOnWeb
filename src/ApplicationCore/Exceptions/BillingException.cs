using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>The requested plan is not offered by this shop.</summary>
    PlanNotFound,

    /// <summary>The billing system understood the request and refused it. The message is safe to show.</summary>
    Rejected,

    /// <summary>Billing settings are missing or wrong (credentials, site, product family).</summary>
    Misconfigured,

    /// <summary>The billing system timed out, throttled us or failed. The outcome of a write is unknown.</summary>
    Unavailable,

    /// <summary>The billing system answered with something we do not understand.</summary>
    Unexpected
}

public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public BillingErrorKind Kind { get; }
}
