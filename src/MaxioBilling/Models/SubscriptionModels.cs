using System;

namespace Microsoft.eShopWeb.MaxioBilling.Models;

/// <summary>
/// The eShopOnWeb identity of the caller, normalized for the billing service.
/// </summary>
public record SubscriptionUserInfo(string UserId, string Email);

/// <summary>
/// A subscribable plan (Maxio product) in the configured product family.
/// </summary>
public record SubscriptionPlanInfo(
    long Id,
    string Handle,
    string? Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard);

/// <summary>
/// A Maxio subscription, mapped to the fields the storefront needs.
/// </summary>
public record SubscriptionInfo(
    long Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    string? Currency,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod);

/// <summary>
/// Outcome of a subscribe request. <see cref="Created"/> is false when an existing,
/// still-active subscription was returned instead of creating a new one (idempotent replay).
/// </summary>
public record SubscribeOutcome(SubscriptionInfo Subscription, long MaxioCustomerId, bool Created);