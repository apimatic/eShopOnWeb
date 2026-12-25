using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlan(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(long Id, string? PlanHandle, string? PlanName,
    long? PriceInCents, string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

internal sealed record EnrollmentResult(SubscriptionDetails Subscription, bool Created);
