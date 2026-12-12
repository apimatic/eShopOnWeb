using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailureKind
{
    /// <summary>The provider rejected the request on its merits (validation); the caller may be able to act on it.</summary>
    Rejected,

    /// <summary>The provider could not be reached, timed out, throttled us, or failed (5xx).</summary>
    Unavailable,

    /// <summary>Our own configuration is wrong: bad credentials, unknown site or product family.</summary>
    Misconfigured,
}

/// <summary>
/// A definite failure talking to the billing provider. Carries only caller-safe text in <see cref="Exception.Message"/>;
/// provider detail stays in <see cref="Exception.InnerException"/> for logs.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(BillingFailureKind kind, string message, int? providerStatusCode = null,
        IReadOnlyList<string>? providerErrors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>HTTP status the provider answered with, when it answered.</summary>
    public int? ProviderStatusCode { get; }

    /// <summary>Validation messages from the provider's error body (safe to show the shopper).</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}

/// <summary>
/// A write was sent but its outcome could not be established, even after re-reading provider state.
/// The write may have landed: callers must record it as unknown, never as failed.
/// </summary>
public class BillingOutcomeUnknownException : Exception
{
    public BillingOutcomeUnknownException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The requested plan handle is not one the configured product family offers.</summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Plan '{planHandle}' is not an available subscription plan.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}
