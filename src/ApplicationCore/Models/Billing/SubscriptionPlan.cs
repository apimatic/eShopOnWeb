using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

/// <summary>
/// A plan that can be subscribed to, projected from the Maxio product catalog.
/// Prices are integer cents, exactly as represented by Maxio.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// A customer's subscription as reported by Maxio.
/// </summary>
public sealed record CustomerSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? Reference);

/// <summary>
/// Result of an idempotent subscribe operation.
/// </summary>
public sealed record SubscribeResult(
    CustomerSubscription Subscription,
    bool AlreadySubscribed);