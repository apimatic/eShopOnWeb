using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    bool IsDefault);

public sealed record SubscriptionSummaryResponse(
    int Id,
    string Reference,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt);

public sealed record SubscribeToPlanRequest(string? PlanHandle);

public sealed record SubscribeToPlanResponse(
    SubscriptionSummaryResponse Subscription,
    bool AlreadySubscribed);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionSummaryResponse> Subscriptions);

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(System.Net.HttpStatusCode statusCode)
        : base("Maxio Billing API returned an unsuccessful response.")
    {
        StatusCode = statusCode;
    }

    public System.Net.HttpStatusCode StatusCode { get; }
}
