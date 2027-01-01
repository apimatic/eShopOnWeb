using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionDto(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt);

public sealed record SubscriptionEnrollmentResult(SubscriptionDto? Subscription, bool InProgress, bool Created);

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException() : base("The requested subscription plan is unavailable.")
    {
    }
}
