using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A recurring plan this store offers (a Maxio product in the configured product family).</summary>
public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

/// <summary>The plans on offer. <see cref="Truncated"/> is true when the catalog read stopped at its page cap.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>The eShopOnWeb user a billing customer stands for.</summary>
/// <param name="Reference">Stable customer key: the canonical eShop user name.</param>
/// <param name="Email">Contact email for the billing customer.</param>
public sealed record Subscriber(string Reference, string Email);

/// <summary>A subscription as Maxio reports it.</summary>
public sealed record SubscriptionSummary(
    int? Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

/// <summary>The outcome of a subscribe request.</summary>
/// <param name="Created">False when the caller already had this subscription (a repeat); it is returned as-is.</param>
public sealed record SubscribeResult(SubscriptionSummary Subscription, bool Created);

/// <summary>A customer's subscriptions to this store's plans, newest first.</summary>
public sealed record SubscriptionList(IReadOnlyList<SubscriptionSummary> Subscriptions);
