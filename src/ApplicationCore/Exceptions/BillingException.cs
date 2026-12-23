using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>Billing settings are missing or invalid, or the provider rejected our credentials/catalog settings.</summary>
    NotConfigured,
    /// <summary>The request itself is unusable (e.g. no plan was specified).</summary>
    InvalidRequest,
    /// <summary>The requested plan does not exist in the configured catalog.</summary>
    PlanNotFound,
    /// <summary>The billing provider understood the request but refused it (validation / business rule).</summary>
    Rejected,
    /// <summary>The billing provider has already received this exact submission (duplicate prevention).</summary>
    DuplicateSubmission,
    /// <summary>An identical request is still being processed, or was recently refused; the caller may retry later.</summary>
    Conflict,
    /// <summary>The billing provider is throttling us.</summary>
    RateLimited,
    /// <summary>The billing provider could not be reached or failed.</summary>
    Unavailable,
    /// <summary>The billing provider did not answer in time; the outcome of the call is unknown.</summary>
    Timeout
}

/// <summary>
/// Raised when a subscription-billing operation cannot be completed. <see cref="Message"/> is safe to
/// show to API callers; it never contains credentials.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, IReadOnlyList<string>? details = null,
        TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
        RetryAfter = retryAfter;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Individual error messages reported by the billing provider, if any.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>How long the caller should wait before retrying, when known.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>True when the provider may or may not have applied the request.</summary>
    public bool OutcomeUnknown => Kind is BillingErrorKind.Timeout or BillingErrorKind.Unavailable;
}
