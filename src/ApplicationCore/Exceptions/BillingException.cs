using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>A transient failure. For writes, the outcome is unknown.</summary>
    Unavailable,

    /// <summary>Missing or invalid settings: credentials, site or catalog.</summary>
    Misconfigured,

    /// <summary>A response that could not be understood.</summary>
    Unexpected
}

public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message,
        IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Messages returned by the billing system.</summary>
    public IReadOnlyList<string> Errors { get; }
}
