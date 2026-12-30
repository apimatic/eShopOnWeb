using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool IsDefault);

public sealed record SubscriptionPlanListResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}

public sealed record SubscriptionDto(
    int? SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    bool IsPending);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed record SubscriptionApiError(string Code, string Message, string TraceId);

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string code, string message, bool outcomeUnknown = false, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public bool OutcomeUnknown { get; }
}
