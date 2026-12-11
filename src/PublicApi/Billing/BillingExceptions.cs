using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>How a billing-provider failure should be presented to the caller.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider refused the request for a reason the caller can act on (e.g. 422 validation).</summary>
    Rejected,
    /// <summary>Our own credentials/configuration were refused (401/403) or are missing. Not the caller's fault.</summary>
    Misconfigured,
    /// <summary>The provider is unreachable, timed out, throttled us or failed (5xx). Retry later.</summary>
    Unavailable,
    /// <summary>The provider answered with a body we could not read.</summary>
    InvalidResponse,
    /// <summary>A write may or may not have been applied by the provider; must be settled by a re-read.</summary>
    OutcomeUnknown,
    /// <summary>A resource the configuration points at (e.g. the product family) does not exist.</summary>
    NotFound,
}

/// <summary>
/// The single exception type the Maxio integration raises. The SDK's exception family is translated
/// into this at the gateway boundary so the rest of the app handles one failure type.
/// Its <see cref="Exception.Message"/> is caller-safe (no URLs, SDK type names or secrets).
/// </summary>
public sealed class BillingProviderException : Exception
{
    public BillingProviderException(
        BillingFailureKind kind,
        string message,
        HttpStatusCode? providerStatus = null,
        IReadOnlyList<string>? providerMessages = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        ProviderMessages = providerMessages ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Validation messages returned by the provider (only for <see cref="BillingFailureKind.Rejected"/>).</summary>
    public IReadOnlyList<string> ProviderMessages { get; }
}

/// <summary>The requested plan is not one the configured product family currently offers.</summary>
public sealed class PlanNotOfferedException : Exception
{
    public PlanNotOfferedException(string planHandle, bool catalogTruncated)
        : base(catalogTruncated
            ? $"Plan '{planHandle}' could not be confirmed as an available plan (the plan list is incomplete)."
            : $"Plan '{planHandle}' is not an available subscription plan.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>Another request for the same user (and plan) is still being processed.</summary>
public sealed class SubscriptionInProgressException : Exception
{
    public SubscriptionInProgressException(string message) : base(message)
    {
    }
}
