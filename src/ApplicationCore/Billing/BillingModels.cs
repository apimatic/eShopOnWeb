using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The eShopOnWeb user a billing customer stands for.</summary>
/// <param name="UserName">The identity user name (the caller's token name claim).</param>
/// <param name="Email">The user's e-mail address.</param>
public sealed record BillingCustomer(string UserName, string Email);

/// <summary>A plan the shopper can subscribe to.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>A subscription held by the shopper, as the billing provider reports it.</summary>
/// <param name="State">The provider's state value, e.g. <c>active</c> or <c>canceled</c>.</param>
/// <param name="NextBillingAt">When the next regularly scheduled charge will be attempted.</param>
public sealed record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

/// <summary>
/// A list read from the billing provider. <see cref="IsComplete"/> is <c>false</c> when the read stopped at
/// its page cap before the provider reported the end of the list, so <see cref="Items"/> may be partial.
/// </summary>
public sealed record BillingList<T>(IReadOnlyList<T> Items, bool IsComplete);

/// <summary>The result of a subscription write.</summary>
/// <param name="Changed">
/// <c>true</c> when this request changed the subscription; <c>false</c> when it was already in the requested
/// state (a repeated request), so nothing was sent to the provider.
/// </param>
public sealed record SubscriptionOutcome(CustomerSubscription Subscription, bool Changed);
