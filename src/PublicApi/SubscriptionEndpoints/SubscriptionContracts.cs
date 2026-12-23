using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsComplete);

public sealed record SubscribeRequest
{
    public string? PlanHandle { get; init; }
}

public sealed record SubscriptionDto(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscribeResponse(
    bool IsPending,
    SubscriptionDto? Subscription,
    string? Message);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionDto> Subscriptions,
    bool HasPendingEnrollment,
    string? PendingPlanHandle);

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string publicMessage, bool isCallerError, Exception? innerException = null)
        : base(publicMessage, innerException)
    {
        StatusCode = statusCode;
        PublicMessage = publicMessage;
        IsCallerError = isCallerError;
    }

    public int StatusCode { get; }

    public string PublicMessage { get; }

    public bool IsCallerError { get; }
}
