using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit);

public sealed record CreateSubscriptionRequest(string ProductHandle);

public sealed record MySubscriptionsResponse(IReadOnlyList<MySubscriptionDto> Subscriptions);

public sealed record MySubscriptionDto(
    long Id,
    string ProductHandle,
    string PlanName,
    string State,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    System.DateTimeOffset? NextBillingAt);
