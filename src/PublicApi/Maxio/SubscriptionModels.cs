using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanView(string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanView> Plans, bool IsTruncated);

public record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate);
