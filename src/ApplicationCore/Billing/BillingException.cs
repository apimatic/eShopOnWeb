using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>What went wrong in a billing operation, in terms a caller can act on.</summary>
public enum BillingErrorKind
{
    /// <summary>The plan or subscription the caller named does not exist for them.</summary>
    NotFound,
    /// <summary>The caller's request is malformed or names something that is not on offer.</summary>
    InvalidRequest,
    /// <summary>The request conflicts with the current state (e.g. switching a canceled subscription).</summary>
    Conflict,
    /// <summary>The billing system refused the request for a reason the caller can act on (its 4xx).</summary>
    Rejected,
    /// <summary>The billing system is unreachable, failing, or misconfigured on our side.</summary>
    Unavailable,
    /// <summary>A write may or may not have happened and could not be confirmed; retrying the same request is safe.</summary>
    OutcomeUnknown,
}

/// <summary>
/// The single failure type the billing integration raises. Messages are caller-safe: they never carry
/// provider SDK type names, URLs or credentials.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, IReadOnlyList<string>? details = null,
        int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
        ProviderStatusCode = providerStatusCode;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Provider-supplied reasons (e.g. validation messages), safe to show to the caller.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>The HTTP status the billing provider answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }
}
