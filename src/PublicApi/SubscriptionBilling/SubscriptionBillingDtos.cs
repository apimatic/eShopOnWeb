using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed record SubscribeRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanResponse> Plans,
    bool IsComplete,
    int? NextPage);

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

public sealed record MySubscriptionsResponse(IReadOnlyList<MySubscriptionResponse> Subscriptions);

public sealed record MySubscriptionResponse(
    int? Id,
    string? Reference,
    string? ProductHandle,
    string? ProductName,
    decimal? Price,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt);

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}
