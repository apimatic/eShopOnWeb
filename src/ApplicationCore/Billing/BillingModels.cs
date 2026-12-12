using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The storefront user a billing operation is for. <paramref name="UserName"/> is the authenticated
/// identity (the token's name claim) and is what the billing customer is keyed on;
/// <paramref name="Email"/> is contact data only.
/// </summary>
public sealed record BillingCustomer(string UserName, string Email);

/// <summary>A recurring plan offered by the storefront.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int IntervalLength,
    string IntervalUnit);

/// <summary>
/// The offered plans. <see cref="IsPartial"/> is true when the provider's catalog could not be read in
/// full (a page cap was reached), so a plan missing from <see cref="Plans"/> may still exist.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);

/// <summary>A shopper's subscription as the billing provider records it.</summary>
public sealed record CustomerSubscription(
    string SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? IntervalLength,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt);

public sealed record CustomerSubscriptionList(IReadOnlyList<CustomerSubscription> Subscriptions);

/// <summary>
/// The outcome of a subscribe call. <see cref="Created"/> is false when the shopper already held a
/// live subscription to the plan and that one is returned — a repeat is a success, not a conflict.
/// </summary>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
