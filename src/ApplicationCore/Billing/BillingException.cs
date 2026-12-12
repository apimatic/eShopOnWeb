using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Why a billing operation did not succeed. Each kind maps to one caller-facing outcome.
/// </summary>
public enum BillingFailureKind
{
    /// <summary>The caller asked for a plan that is not offered.</summary>
    PlanNotOffered,

    /// <summary>The caller already holds a live subscription to a different plan of this catalog.</summary>
    AlreadySubscribedToOtherPlan,

    /// <summary>The billing system refused the request as invalid; <see cref="BillingException.Errors"/> carries its reasons.</summary>
    Rejected,

    /// <summary>The billing system is busy, unreachable or did not answer in time; the request is safe to repeat.</summary>
    Unavailable,

    /// <summary>This deployment's billing configuration (credentials, site, product family) is wrong.</summary>
    Misconfigured,

    /// <summary>The billing system answered with something that could not be understood.</summary>
    InvalidResponse,
}

/// <summary>
/// A billing failure carrying only caller-safe text. Provider exceptions are kept as <see cref="Exception.InnerException"/>
/// for logs and never surface on the wire.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Validation messages returned by the billing system (only for <see cref="BillingFailureKind.Rejected"/>).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>For <see cref="BillingFailureKind.AlreadySubscribedToOtherPlan"/>: the subscription the shopper already holds.</summary>
    public CustomerSubscription? ExistingSubscription { get; init; }
}
