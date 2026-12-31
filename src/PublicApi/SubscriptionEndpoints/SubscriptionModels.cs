using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated,
    int? NextPage);

public sealed record SubscribeToPlanRequest(string ProductHandle);

public sealed record SubscriptionSummaryDto(
    int? SubscriptionId,
    string? ProductHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    bool IsPending = false);

public sealed record SubscriptionOperationResponse(
    bool IsPending,
    bool IsReplay,
    SubscriptionSummaryDto? Subscription,
    string Message);

public sealed record MySubscriptionsResponse(
    bool IsPending,
    IReadOnlyList<SubscriptionSummaryDto> Subscriptions,
    string Message);

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(
        string operation,
        string message,
        int? providerStatusCode = null,
        bool outcomeMayBeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Operation = operation;
        ProviderStatusCode = providerStatusCode;
        OutcomeMayBeUnknown = outcomeMayBeUnknown;
    }

    public string Operation { get; }

    public int? ProviderStatusCode { get; }

    public bool OutcomeMayBeUnknown { get; }
}
