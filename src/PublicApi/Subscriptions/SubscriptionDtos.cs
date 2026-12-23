using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

public sealed record SubscribeToPlanRequest(string? PlanHandle);

public sealed record MySubscriptionResponse(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    string? Reference);

internal sealed record SubscriptionCreationResult(MySubscriptionResponse Subscription, bool CreatedNow);

internal sealed record MaxioCustomer(int Id, string Reference);

internal sealed record MaxioSubscription(
    int Id,
    string? ProductHandle,
    string? ProductName,
    long? ProductPriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    string? Reference);

internal sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operation, System.Net.HttpStatusCode statusCode)
        : base($"Maxio operation '{operation}' failed with HTTP {(int)statusCode}.")
    {
        Operation = operation;
        StatusCode = statusCode;
    }

    public string Operation { get; }

    public System.Net.HttpStatusCode StatusCode { get; }
}

internal sealed class SubscriptionEnrollmentInProgressException : Exception
{
    public SubscriptionEnrollmentInProgressException()
        : base("A subscription request for this plan is already in progress.")
    {
    }
}

internal sealed class SubscriptionOutcomeUnknownException : Exception
{
    public SubscriptionOutcomeUnknownException()
        : base("Maxio may have accepted the request. Check the account subscriptions before retrying.")
    {
    }
}
