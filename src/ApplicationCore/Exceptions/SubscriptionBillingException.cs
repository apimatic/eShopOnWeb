using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What went wrong in a subscription billing operation, from the caller's point of view.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller sent something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or does not belong to the caller.</summary>
    NotFound,
    /// <summary>The subscription's current state does not allow the request.</summary>
    Conflict,
    /// <summary>The billing provider refused the request; <see cref="SubscriptionBillingException.Details"/> carries its reasons.</summary>
    Rejected,
    /// <summary>The billing provider failed, is unreachable, or is misconfigured on our side.</summary>
    ProviderUnavailable,
    /// <summary>The billing provider is throttling us, or a list could not be read completely; try again later.</summary>
    TryAgainLater,
    /// <summary>A read did not answer in time; nothing was changed.</summary>
    Timeout,
    /// <summary>A write was sent but its outcome could not be confirmed; it may or may not have taken effect.</summary>
    OutcomeUnknown,
}

/// <summary>
/// A subscription billing failure carrying a caller-safe message. Never carries provider credentials or
/// SDK internals in <see cref="Exception.Message"/>.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingErrorKind kind, string message, IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Provider-supplied reasons for a <see cref="BillingErrorKind.Rejected"/> request (safe to show).</summary>
    public IReadOnlyList<string> Details { get; }
}
