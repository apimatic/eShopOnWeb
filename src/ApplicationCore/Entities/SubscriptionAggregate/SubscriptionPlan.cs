using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>
/// The plans on offer. <paramref name="Truncated"/> is true when the billing system holds more plans than were read.
/// </summary>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);
