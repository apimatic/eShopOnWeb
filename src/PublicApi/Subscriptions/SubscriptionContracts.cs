using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansRequest
{
}

public sealed class MySubscriptionsRequest
{
}

public sealed class CreateSubscriptionRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed record SubscriptionPlanDto(
    string PlanHandle,
    string Name,
    string? Description,
    decimal? Price,
    long? PriceInCents,
    string? Currency,
    int? BillingInterval,
    string? BillingIntervalUnit,
    bool PaymentMethodRequired);

public sealed record MySubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    string? State,
    decimal? Price,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt);

public sealed record SubscriptionEnrollmentResult(MySubscriptionDto Subscription, bool Created);

public sealed class SubscriptionFlowException : Exception
{
    public SubscriptionFlowException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
