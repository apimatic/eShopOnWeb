using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanResponse> Plans);

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

public sealed record SubscribeRequest
{
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string PlanHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionResponse(
    int Id,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionResponse> Subscriptions);

public sealed class SubscriptionBillingException(int statusCode, string title) : Exception(title)
{
    public int StatusCode { get; } = statusCode;

    public string Title { get; } = title;
}
