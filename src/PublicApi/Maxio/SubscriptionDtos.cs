using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanInfo(string Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);

public record PlanCatalog(IReadOnlyList<PlanInfo> Plans, bool IsComplete);

public record SubscriptionInfo(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);
