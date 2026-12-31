using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan offered by the billing system.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans on offer. <see cref="Truncated"/> is set when there were more than could be read.</summary>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as the billing system reports it.</summary>
public record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    string? Reference,
    bool HasEnded);

/// <summary>The eShopOnWeb user on whose behalf a billing call is made.</summary>
public record Subscriber(string UserName, string Email)
{
    /// <summary>
    /// Key tying the user to their billing customer. Derived from the user name because it is stable
    /// across restarts and databases, and Identity treats user names case-insensitively.
    /// </summary>
    public string CustomerReference => UserName.Trim().ToLowerInvariant();
}

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

public enum SubscribeOutcome
{
    /// <summary>A new subscription was created by this request.</summary>
    Created,

    /// <summary>The shopper already held this plan; nothing was created.</summary>
    AlreadySubscribed,

    /// <summary>The billing system did not confirm the result; it will be settled by a later request.</summary>
    Pending
}

public record SubscribeResult(SubscribeOutcome Outcome, CustomerSubscription? Subscription);
