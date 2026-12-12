using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The shopper subscribing: the stable identity user name and the email to bill.</summary>
public sealed record Subscriber(string UserName, string Email);

/// <summary>A plan offered for subscription.</summary>
/// <param name="Handle">Stable plan identifier; what a subscribe request names.</param>
/// <param name="PriceInCents">Recurring price per <paramref name="Interval"/> <paramref name="IntervalUnit"/>.</param>
/// <param name="IntervalUnit">Billing interval unit as the provider reports it (e.g. <c>month</c>, <c>day</c>).</param>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The offered plans.</summary>
/// <param name="Truncated">
/// True when the provider's catalog was larger than this service reads in one request, so
/// <paramref name="Plans"/> is incomplete.
/// </param>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as the billing provider holds it.</summary>
/// <param name="Id">The provider's subscription id.</param>
/// <param name="State">Provider state (e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>), passed through verbatim.</param>
/// <param name="PriceInCents">The recurring price of the subscribed plan.</param>
/// <param name="NextBillingAt">When the next charge is attempted; null when the provider reports none (e.g. canceled).</param>
/// <param name="CurrentPeriodEndsAt">End of the current billing period.</param>
public sealed record SubscriptionDetails(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);
