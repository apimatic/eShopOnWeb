using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb shopper as the billing system sees them. <see cref="Reference"/> is the stable Maxio customer reference.</summary>
public sealed record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>A subscription plan offered by the configured Maxio product family.</summary>
public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The offered plans. <see cref="Truncated"/> is true when the catalog was larger than the page cap and the list is incomplete.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

/// <summary>A shopper's subscription as held in Maxio.</summary>
public sealed record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

/// <summary>Result of a subscribe: <see cref="Created"/> is false when the shopper already held a live subscription to that plan.</summary>
public sealed record SubscribeOutcome(SubscriptionDto Subscription, bool Created);

/// <summary>Result of a switch or cancel: <see cref="Changed"/> is false when the subscription was already in the requested state.</summary>
public sealed record ChangeOutcome(SubscriptionDto Subscription, bool Changed);
