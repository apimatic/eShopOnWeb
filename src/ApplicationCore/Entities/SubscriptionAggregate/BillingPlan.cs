using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A plan a shopper can subscribe to, as published by the billing provider.
/// </summary>
public record BillingPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    int? TrialInterval,
    long? InitialChargeInCents,
    bool RequiresPaymentMethod)
{
    public decimal? Price => PriceInCents / 100m;
}

/// <summary>
/// The plans on offer. <see cref="IsTruncated"/> is true when the provider had more plans than were read.
/// </summary>
public record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool IsTruncated);
