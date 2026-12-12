using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum SubscriptionBillingFailure
{
    /// <summary>The caller's request is invalid (e.g. an unknown plan). Maps to 400.</summary>
    InvalidRequest,
    /// <summary>The billing provider rejected the request on its merits (validation). Maps to 422.</summary>
    Rejected,
    /// <summary>The same subscribe request is already being processed. Maps to 409.</summary>
    InProgress,
    /// <summary>A write may or may not have landed; it is recorded and will be settled. Retrying is safe. Maps to 503.</summary>
    OutcomeUnknown,
    /// <summary>The billing provider is unreachable, timed out, failed, or our integration is misconfigured. Maps to 502/503.</summary>
    ProviderUnavailable,
}

/// <summary>
/// The single failure type the subscription billing integration surfaces. <see cref="Exception.Message"/> is
/// always caller-safe: it never carries provider internals, URLs, credentials or SDK type names.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public SubscriptionBillingFailure Failure { get; }

    /// <summary>Seconds after which a retry is sensible, when the failure is transient.</summary>
    public int? RetryAfterSeconds { get; init; }
}
