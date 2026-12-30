using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(string Handle, string Name, long? PriceInCents);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool HasMore,
    int? NextPage);

public sealed record SubscribeRequest(string PlanHandle);

public sealed record SubscriptionDto(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscriptionActionResponse(
    string PlanHandle,
    bool Pending,
    SubscriptionDto? Subscription);
