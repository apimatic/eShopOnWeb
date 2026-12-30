using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool HasMore);

public sealed class SubscribeRequest
{
    public string ProductHandle { get; set; } = string.Empty;
}

public sealed record SubscriptionSummaryDto(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscribeResponse(
    bool IsPending,
    SubscriptionSummaryDto? Subscription);

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string safeMessage)
        : base(safeMessage)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
