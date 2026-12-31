using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed record SubscribeToPlanRequest
{
    public required string ProductHandle { get; init; }
}

public sealed record SubscriptionDto(
    int Id,
    string Reference,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDate);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
