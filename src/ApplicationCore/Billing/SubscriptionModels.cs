using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system of record.
/// </summary>
/// <param name="Handle">Stable plan identifier (the billing system's product handle).</param>
/// <param name="Name">Display name.</param>
/// <param name="Description">Optional description.</param>
/// <param name="PriceInCents">Recurring price in the site's minor currency unit.</param>
/// <param name="Interval">Billing interval length (e.g. 1).</param>
/// <param name="IntervalUnit">Billing interval unit as reported by the billing system (e.g. "month").</param>
/// <param name="Currency">ISO currency code of the price (the billing site's currency), when known.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? Currency);

/// <summary>
/// The plans offered to shoppers. <see cref="IsComplete"/> is false when the catalog walk stopped at its
/// safety cap before the billing system said there was nothing more — the list may then be missing plans.
/// </summary>
public record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>
/// A shopper's subscription as held by the billing system of record.
/// </summary>
public record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CreatedAt);

/// <summary>
/// The shopper's subscriptions. <see cref="IsComplete"/> is false when the read may have been cut short.
/// </summary>
public record CustomerSubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions, bool IsComplete);

/// <summary>
/// Outcome of a subscribe request. <see cref="Created"/> is false when the shopper already held this
/// subscription (a repeated or concurrent request) and the existing one is returned.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

/// <summary>
/// The eShopOnWeb shopper a billing operation is performed for.
/// </summary>
/// <param name="UserName">The authenticated user name (stable identity; keys the billing customer).</param>
/// <param name="Email">The shopper's email address, used when the billing customer is first created.</param>
public record BillingShopper(string UserName, string Email);
