using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The shopper a subscription belongs to. Reference is the stable, token-derived identity key.</summary>
public sealed record SubscriberIdentity(string Reference, string Email, string FirstName, string LastName);

/// <summary>A subscription plan the shop offers (read live from the billing system).</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

/// <summary>A shopper's subscription as the billing system holds it.</summary>
public sealed record SubscriptionInfo(
    long Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt);

public enum SubscriptionFailureKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,
    /// <summary>The billing system refused the request for a reason the caller can act on.</summary>
    Rejected,
    /// <summary>The billing system is unreachable, slow, misconfigured or answered unreadably.</summary>
    Unavailable
}

public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }

    public SubscriptionException(SubscriptionFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}
