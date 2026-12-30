using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool HasMore);

public sealed record SubscriptionDetails(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    string? State, DateTimeOffset? NextBillingDate);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

public sealed record SubscriptionPendingResponse(string Status);
