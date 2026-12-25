using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed record SubscriptionDto(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);
