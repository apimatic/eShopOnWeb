using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed class SubscribeRequest
{
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionDto(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentDate);

public sealed record SubscribeResponse(
    SubscriptionDto? Subscription,
    bool IsPending,
    bool WasAlreadySubscribed);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
