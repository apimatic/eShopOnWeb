using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The eShopOnWeb user a billing operation is performed for.</summary>
/// <param name="UserId">Identity user id; used in logs only.</param>
/// <param name="UserName">Stored user name; identifies the customer at the billing provider.</param>
/// <param name="Email">Email address sent to the billing provider.</param>
public record Shopper(string UserId, string UserName, string Email);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Plans">The plans on offer.</param>
/// <param name="IsTruncated">True when there are more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public record CustomerSubscription(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt);

public enum SubscribeOutcome
{
    Created,
    AlreadySubscribed,

    /// <summary>The provider may or may not have created the subscription; asking again settles it.</summary>
    Unconfirmed
}

/// <param name="Outcome">What happened.</param>
/// <param name="Subscription">Null only when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.Unconfirmed"/>.</param>
public record SubscribeResult(SubscribeOutcome Outcome, CustomerSubscription? Subscription);
