using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// What went wrong with a billing request, independent of the provider. The API boundary maps each kind
/// onto an HTTP status.
/// </summary>
public enum BillingFailureKind
{
    /// <summary>The caller sent something invalid (for example a plan handle that is not offered).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or does not belong to the caller.</summary>
    NotFound,
    /// <summary>The request conflicts with the subscription's current state.</summary>
    Conflict,
    /// <summary>The billing provider refused the request; <see cref="SubscriptionBillingException.Details"/> carries its reasons.</summary>
    Rejected,
    /// <summary>The billing provider could not be reached, failed, or refused our own credentials/quota.</summary>
    ProviderUnavailable,
    /// <summary>The billing provider did not answer within the time budget (a read).</summary>
    ProviderTimeout,
    /// <summary>A write may or may not have taken effect: the connection failed after it was sent and a follow-up read found no trace of it.</summary>
    OutcomeUnknown,
}

/// <summary>
/// A billing failure carrying only caller-safe text. Provider exceptions stay in <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailureKind kind, string message, IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Reasons the provider gave for a refusal (its own validation messages), safe to show the caller.</summary>
    public IReadOnlyList<string> Details { get; }
}
