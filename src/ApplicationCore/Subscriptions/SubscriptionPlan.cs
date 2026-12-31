using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan a shopper can subscribe to, identified by its stable handle.</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="Plans">The plans on offer.</param>
/// <param name="Truncated">True when the provider holds more plans than were read.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);
