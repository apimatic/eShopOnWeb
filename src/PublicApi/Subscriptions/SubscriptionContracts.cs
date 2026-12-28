using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeToPlanRequest
{
    public string PlanHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanResponse> Plans,
    int PagesRead,
    bool IsTruncated);

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? PaymentMethodRequired,
    bool? Taxable);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionDetailsResponse> Subscriptions);

public sealed record MySubscriptionsOperationResult(
    MySubscriptionsResponse? Response,
    bool IsPending);

public sealed record SubscriptionDetailsResponse(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt);

public sealed record SubscribeToPlanResponse(
    int? SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    bool IsExisting);

public sealed record SubscribeOperationResult(
    SubscribeToPlanResponse? Subscription,
    bool IsPending);

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string title, string detail) : base(detail)
    {
        StatusCode = statusCode;
        Title = title;
    }

    public int StatusCode { get; }

    public string Title { get; }
}

internal static class MaxioEndpointResults
{
    public static IResult FromException(MaxioBillingException exception) =>
        Results.Problem(
            statusCode: exception.StatusCode,
            title: exception.Title,
            detail: exception.Message);
}
