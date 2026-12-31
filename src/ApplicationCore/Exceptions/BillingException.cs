using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>Billing settings are missing, invalid or refused by the billing system.</summary>
    NotConfigured,

    /// <summary>The billing system could not be reached, failed or throttled us.</summary>
    Unavailable,

    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>The billing system has already received a request with the same uniqueness token.</summary>
    DuplicateSubmission,

    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>The plan needs a payment method, which this application does not collect.</summary>
    PaymentMethodRequired,

    /// <summary>A matching subscription request is still being processed.</summary>
    InProgress
}

/// <summary>
/// A subscription billing failure. <see cref="Exception.Message"/> is safe to show to API callers.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>True when a write may or may not have taken effect, e.g. after a timeout.</summary>
    public bool OutcomeUnknown { get; init; }

    public TimeSpan? RetryAfter { get; init; }

    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}
