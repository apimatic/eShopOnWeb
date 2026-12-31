using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the provider holds more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);
