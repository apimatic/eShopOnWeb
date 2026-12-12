using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. The <see cref="Handle"/> is the stable identifier
/// (billing-system numeric ids are not stable across catalog re-seeds, handles are).
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans offered by the configured product family.
/// <see cref="Truncated"/> is true when the catalog could not be read to its end (a page cap was hit),
/// so <see cref="Plans"/> may be missing entries.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>The eShopOnWeb shopper a billing customer stands for.</summary>
/// <param name="UserName">The authenticated user name (the stable identity carried by the API token).</param>
/// <param name="Email">The user's e-mail address.</param>
public sealed record Subscriber(string UserName, string Email);

/// <summary>A subscription as held by the billing system of record.</summary>
public sealed record BillingSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Subscription">The subscription the shopper holds for the requested plan.</param>
/// <param name="Created">
/// True when this request created it; false when an earlier (or concurrent) request for the same
/// shopper and plan already had — both are a success.
/// </param>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);
