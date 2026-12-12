using System;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for every recurring-billing failure. <see cref="Exception.Message"/> is always caller-safe
/// (no provider URLs, credentials or SDK type names).
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The requested plan handle is not one the configured catalog offers.</summary>
public sealed class UnknownSubscriptionPlanException : BillingException
{
    public UnknownSubscriptionPlanException(string planHandle)
        : base($"'{planHandle}' is not an available subscription plan.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>What kind of billing-provider failure occurred — decides how it is presented to callers.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider refused the request's content (validation). The caller may be able to act on it.</summary>
    Rejected,

    /// <summary>The provider is unreachable, slow, throttling or failing (5xx/429/transport/timeout). Retrying later may succeed.</summary>
    Unavailable,

    /// <summary>
    /// A write may or may not have been carried out (the connection failed after sending) and the
    /// provider could not confirm it. Repeating the same request is safe: it converges on the one record.
    /// </summary>
    OutcomeUnknown,

    /// <summary>
    /// Our own integration is misconfigured or the provider answered something unreadable (credentials refused,
    /// configured product family missing, malformed response). Not the caller's fault.
    /// </summary>
    Misconfigured,
}

/// <summary>A failure talking to the billing provider, translated into a caller-safe form.</summary>
public sealed class BillingProviderException : BillingException
{
    public BillingProviderException(BillingFailureKind kind, string message, HttpStatusCode? providerStatus = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status the provider answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }
}
