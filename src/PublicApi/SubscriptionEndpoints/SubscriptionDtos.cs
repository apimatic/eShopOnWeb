using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class SubscribeRequest
{
    [Required]
    [StringLength(255)]
    public string PlanHandle { get; init; } = "";
}

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
