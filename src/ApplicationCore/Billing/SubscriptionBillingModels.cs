using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. The billing system of record owns it; eShopOnWeb never stores it.
/// </summary>
/// <param name="Handle">The stable, provider-side identifier of the plan. Subscribe requests name a plan by it.</param>
/// <param name="PriceInCents">Recurring price per billing interval, in the smallest currency unit.</param>
/// <param name="Interval">Length of one billing interval, counted in <paramref name="IntervalUnit"/>.</param>
/// <param name="IntervalUnit">Unit of the billing interval as the provider reports it (for example "month").</param>
/// <param name="Currency">The billing site's currency (ISO code), when the provider reports it.</param>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? Currency);

/// <summary>
/// The plans on offer. <see cref="IsComplete"/> is <c>false</c> when the listing stopped at a safety cap before the
/// provider reported the end of the list, so <see cref="Plans"/> may be missing entries.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>The eShopOnWeb user a subscription is for.</summary>
/// <param name="UserName">The authenticated user name (the identity the caller's token carries).</param>
/// <param name="Email">The user's email address, used for the billing customer record.</param>
public sealed record Subscriber(string UserName, string Email);

/// <summary>A shopper's subscription as the billing system of record reports it.</summary>
/// <param name="State">The provider's subscription state, verbatim (for example "active").</param>
/// <param name="PriceInCents">The recurring amount the subscription is billed per interval.</param>
/// <param name="NextBillingAt">When the next regularly scheduled charge will be attempted.</param>
public sealed record BillingSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CreatedAt);

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Created"><c>true</c> when this request enrolled the shopper; <c>false</c> when the same enrollment
/// already existed (a repeated or concurrent request for the same user and plan).</param>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);
