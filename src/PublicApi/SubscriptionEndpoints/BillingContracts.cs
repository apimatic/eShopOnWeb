using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);
public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);
public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public sealed record SubscriptionDetails(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions,
    IReadOnlyList<string> PendingPlanHandles);
public sealed record SubscribeResponse(string Status, string PlanHandle, SubscriptionDetails? Subscription);

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
