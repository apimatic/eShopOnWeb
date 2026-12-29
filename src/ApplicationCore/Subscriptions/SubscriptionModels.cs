using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The authenticated shopper, as the billing system must know them.</summary>
/// <param name="Reference">Stable external reference (the eShop user id); the Maxio customer lookup key.</param>
public sealed record SubscriberIdentity(string Reference, string Email, string UserName);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

/// <param name="Complete">False only when our own page cap stopped the walk; every page that was requested arrived.</param>
public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Complete);

public sealed record SubscriptionSummary(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);
