using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Who is being billed. <see cref="Reference"/> is the stable, unique key of the Maxio customer.</summary>
public sealed record BillingCustomerIdentity(string Reference, string Email, string FirstName, string LastName);

/// <summary>A plan (Maxio product) offered by the configured product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The offered plans. <see cref="Truncated"/> is true when the page cap stopped the walk before the
/// provider signalled the end, so the list may be incomplete.
/// </summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as Maxio reports it.</summary>
public sealed record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt);

/// <param name="Changed">True when this request's write produced the state; false when Maxio already held it.</param>
public sealed record SubscriptionOutcome(CustomerSubscription Subscription, bool Changed);
