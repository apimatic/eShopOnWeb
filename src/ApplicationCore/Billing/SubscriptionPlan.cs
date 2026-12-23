using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan a shopper can subscribe to.</summary>
/// <param name="Currency">ISO code of the billing site's currency, or null when it could not be determined.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="IsTruncated">True when the catalog holds more plans than were read, so <paramref name="Plans"/> is partial.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
