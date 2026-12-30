using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan offered for subscription — a product in the configured Maxio product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod)
{
    public decimal Price => PriceInCents / 100m;
}

/// <summary>The offered plans, and whether the catalog could be read completely.</summary>
/// <param name="IsComplete">False when the page cap was reached before Maxio signalled the end; the list is then partial.</param>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>Who the caller is, as far as billing is concerned.</summary>
/// <param name="Reference">Stable key of the eShopOnWeb user; sent to Maxio as the customer <c>reference</c>.</param>
public sealed record Subscriber(string Reference, string Email, string FirstName, string LastName);

/// <summary>A shopper's subscription as returned to API callers.</summary>
public sealed record SubscriptionSummary(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt)
{
    public decimal? Price => PriceInCents is { } cents ? cents / 100m : null;
}

/// <summary>Outcome of a subscribe: the subscription, and whether this request created it.</summary>
public sealed record SubscribeOutcome(SubscriptionSummary Subscription, bool Created);
