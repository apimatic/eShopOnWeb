using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit, bool RequiresPaymentMethod);

public sealed record SubscriptionDetails(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

public sealed record SubscribeRequest(string? PlanHandle);
