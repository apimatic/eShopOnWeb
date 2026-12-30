using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The authenticated shopper as the billing system sees them.
/// </summary>
/// <param name="CustomerReference">Stable, PII-free key for the shopper; the billing customer's unique reference.</param>
/// <param name="Email">Contact e-mail sent to the billing system when the customer is first created.</param>
public sealed record BillingShopper(string CustomerReference, string Email);

/// <summary>A plan a shopper can subscribe to.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plan catalog. <see cref="IsPartial"/> is true when the read stopped at its page cap.</summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);

/// <summary>A shopper's subscription as held by the billing system.</summary>
public sealed record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    string? PendingPlanHandle);

/// <summary>
/// A shopper's subscriptions. <see cref="IsPartial"/> is true when the provider's answer may have been cut short.
/// </summary>
public sealed record CustomerSubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions, bool IsPartial);
