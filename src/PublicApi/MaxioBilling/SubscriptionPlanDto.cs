using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool Truncated);
