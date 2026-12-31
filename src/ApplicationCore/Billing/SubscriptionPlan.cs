using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <param name="Plans">The plans on offer.</param>
/// <param name="Truncated">True when the catalog was larger than what was read, so plans are missing.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);
