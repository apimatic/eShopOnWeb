using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan the shopper can subscribe to. Prices are in the currency's minor unit (cents).
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans offered by the configured product family. <see cref="IsTruncated"/> is true when the
/// listing hit the page cap and more plans may exist than <see cref="Plans"/> holds.
/// </summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

/// <summary>
/// One of the shopper's subscriptions as the billing system of record reports it.
/// </summary>
public sealed record BillingSubscription(
    int Id,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

/// <summary>
/// The outcome of a subscribe/switch/cancel request. <see cref="AlreadyInRequestedState"/> is true when
/// nothing had to change at the billing provider (a repeat of an earlier request).
/// </summary>
public sealed record SubscriptionChangeResult(BillingSubscription Subscription, bool AlreadyInRequestedState);

/// <summary>
/// The authenticated shopper as the billing integration sees them.
/// </summary>
/// <param name="UserName">The eShopOnWeb user name (an email address) taken from the caller's token.</param>
public sealed record BillingCustomerIdentity(string UserName);
