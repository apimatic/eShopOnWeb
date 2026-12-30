using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shopper as the billing provider knows them. <see cref="Reference"/> is the stable, unique key that ties
/// the eShop identity to exactly one billing customer; it must never change for a given user.
/// </summary>
public sealed record Subscriber(string Reference, string Email, string FirstName, string LastName);

/// <summary>A purchasable recurring plan.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plan catalog. <see cref="IsComplete"/> is false when the listing stopped at the safety cap before the
/// provider signalled the end, i.e. <see cref="Plans"/> may be missing entries.
/// </summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>A subscription as reported by the billing provider.</summary>
public sealed record SubscriptionDetails(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <summary>
/// The result of a subscription write. <see cref="AlreadyInRequestedState"/> is true when nothing had to be sent
/// because the subscription was already in the requested state (a repeated request, e.g. a double-click).
/// </summary>
public sealed record SubscriptionOutcome(SubscriptionDetails Subscription, bool AlreadyInRequestedState);
