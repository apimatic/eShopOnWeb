using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    int? BillingInterval,
    string? BillingIntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);

public sealed class SubscribeToPlanRequest
{
    public required string PlanHandle { get; init; }
}

public sealed record SubscriptionConfirmationDto(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    int? BillingInterval,
    string? BillingIntervalUnit,
    DateTimeOffset? NextBillingDate);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionConfirmationDto> Subscriptions);

public sealed class MaxioIntegrationException : Exception
{
    public MaxioIntegrationException(int statusCode, string title, string detail, Exception? innerException = null)
        : base(detail, innerException)
    {
        StatusCode = statusCode;
        Title = title;
    }

    public int StatusCode { get; }
    public string Title { get; }
}
