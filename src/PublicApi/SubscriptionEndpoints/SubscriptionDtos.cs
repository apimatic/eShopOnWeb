using System;
using System.Collections.Generic;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsPartial);

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

public sealed record MySubscriptionsResponse(IReadOnlyList<MySubscriptionDto> Subscriptions);

public sealed record MySubscriptionDto(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingAt);

public sealed record CreateSubscriptionBody(string? PlanHandle);

public sealed record SubscriptionPlansEndpointRequest(CancellationToken CancellationToken);
public sealed record MySubscriptionsEndpointRequest(string? UserId, CancellationToken CancellationToken);
public sealed record CreateSubscriptionEndpointRequest(string? PlanHandle, string? UserId, CancellationToken CancellationToken);

public sealed record SubscribeResult(MySubscriptionDto Subscription, bool WasCreated);
