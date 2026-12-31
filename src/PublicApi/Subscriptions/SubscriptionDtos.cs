using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed record SubscribeToPlanRequest
{
    public required string PlanHandle { get; init; }
}

public sealed record SubscriptionSummary(
    int? SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscriptionEnrollmentResponse(
    string Status,
    SubscriptionSummary? Subscription,
    string? Message);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionSummary> Subscriptions);

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
