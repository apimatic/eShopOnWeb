using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlan(string Handle, string? Name, string? Description, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit);

public sealed record SubscriptionDetails(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

internal sealed class BillingFailure(int statusCode, string title) : Exception(title)
{
    public int StatusCode { get; } = statusCode;
}
