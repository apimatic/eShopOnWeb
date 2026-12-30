using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The single failure type the billing integration raises. <see cref="Exception.Message"/> is always
/// safe to show to an API caller: it never carries provider internals, credentials, or request bodies.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, Exception? innerException = null)
        : this(kind, message, Array.Empty<string>(), innerException)
    {
    }

    public BillingException(BillingFailureKind kind, string message, IReadOnlyList<string> details, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Business reasons reported by the billing system (for example validation messages).</summary>
    public IReadOnlyList<string> Details { get; }
}
