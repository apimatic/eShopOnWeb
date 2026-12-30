using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Base type for every failure the subscription-billing capability surfaces. Carries the HTTP status the
/// PublicApi boundary answers with and a caller-safe message (never an SDK message, type name or URL).
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(HttpStatusCode status, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The status the PublicApi answers with.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>Caller-actionable detail (e.g. the provider's validation messages).</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>The request named a plan that is not offered in the configured product family.</summary>
public sealed class UnknownPlanException : BillingException
{
    public UnknownPlanException(string planHandle)
        : base(HttpStatusCode.BadRequest, $"'{planHandle}' is not an available subscription plan.") { }
}

/// <summary>The request was malformed (missing plan handle, ...).</summary>
public sealed class InvalidBillingRequestException : BillingException
{
    public InvalidBillingRequestException(string message) : base(HttpStatusCode.BadRequest, message) { }
}

/// <summary>The subscription does not exist or does not belong to the caller.</summary>
public sealed class SubscriptionNotFoundException : BillingException
{
    public SubscriptionNotFoundException(int subscriptionId)
        : base(HttpStatusCode.NotFound, $"Subscription {subscriptionId} was not found.") { }
}

/// <summary>The subscription's state does not allow the requested change.</summary>
public sealed class SubscriptionStateConflictException : BillingException
{
    public SubscriptionStateConflictException(string message) : base(HttpStatusCode.Conflict, message) { }
}

/// <summary>The shopper's account lacks data the billing system needs (e.g. an email address).</summary>
public sealed class ShopperProfileException : BillingException
{
    public ShopperProfileException(string message) : base(HttpStatusCode.UnprocessableEntity, message) { }
}

/// <summary>What kind of provider failure occurred — decides the boundary status and whether a write may have landed.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider answered with a 4xx about the caller's request.</summary>
    Rejected,
    /// <summary>Our own credentials/quota/configuration are wrong (401/403/429, missing family, auth scheme).</summary>
    Configuration,
    /// <summary>The provider failed (5xx) or answered with a body that could not be read.</summary>
    Faulted,
    /// <summary>No usable answer (connection failure, timeout): the outcome of a write is unknown.</summary>
    Unavailable,
}

/// <summary>A failure talking to Maxio, translated at the integration boundary.</summary>
public sealed class BillingProviderException : BillingException
{
    public BillingProviderException(BillingFailureKind kind, HttpStatusCode status, string message,
        HttpStatusCode? providerStatus = null, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(status, message, errors, inner)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The status Maxio answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }
}
