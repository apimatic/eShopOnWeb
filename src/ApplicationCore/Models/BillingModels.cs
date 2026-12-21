using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>
/// The eShopOnWeb identity needed to create a billing relationship. StableKey is
/// the durable login key used in Maxio references; it does not change when the
/// backing store is re-seeded (as happens with the in-memory database).
/// </summary>
public sealed record BillingCustomer(string UserId, string Email, string DisplayName, string StableKey);

/// <summary>
/// A subscribable plan as advertised by the configured Maxio product family.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    long PricePointId);

/// <summary>
/// A Maxio subscription projected for display in the shopper's account.
/// </summary>
public sealed record UserSubscription(
    long Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    decimal Price,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset CreatedAt,
    bool CancelAtEndOfPeriod);

/// <summary>
/// <paramref name="CreatedNew"/> is false when an existing subscription was returned,
/// which is what makes a double-click on Subscribe safe.
/// </summary>
public sealed record SubscribeResult(UserSubscription Subscription, bool CreatedNew);
