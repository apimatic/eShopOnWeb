using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan offered by the configured billing product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

/// <summary>
/// The plans of the configured product family. <see cref="IsPartial"/> is true when the listing stopped at the
/// page cap before the provider signalled the end, so <see cref="Plans"/> may be missing entries.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);

/// <summary>A subscription as the billing provider currently reports it.</summary>
public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt)
{
    /// <summary>Provider states after which a subscription no longer bills.</summary>
    public bool IsTerminated => State is "canceled" or "expired" or "failed_to_create";
}

/// <summary>Who the provider customer is created for.</summary>
public sealed record BillingCustomerProfile(string Reference, string Email, string FirstName, string LastName);

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already holds a subscription to the requested plan; it is returned unchanged.</summary>
    AlreadySubscribed,

    /// <summary>The enrollment is in flight or its outcome is still being settled with the provider.</summary>
    Pending,
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, BillingSubscription? Subscription, string PlanHandle);

public sealed record MySubscriptionsResult(IReadOnlyList<BillingSubscription> Subscriptions, bool HasPendingEnrollment);
