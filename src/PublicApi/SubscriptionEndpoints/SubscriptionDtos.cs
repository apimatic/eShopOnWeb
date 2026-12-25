using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit);

public sealed record MySubscriptionDto(
    long SubscriptionId,
    string? PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt);

public sealed record SubscribeResult(MySubscriptionDto Subscription, bool Created);

public sealed class SubscribeRequest
{
    public string ProductHandle { get; set; } = string.Empty;
}

public sealed class SubscriptionNotFoundException : Exception
{
    public SubscriptionNotFoundException(string message) : base(message) { }
}

public sealed class SubscriptionInProgressException : Exception
{
    public SubscriptionInProgressException() : base("A subscription request for this plan is already in progress.") { }
}

public sealed class SubscriptionAccountNotFoundException : Exception
{
    public SubscriptionAccountNotFoundException() : base("The authenticated account could not be found.") { }
}
