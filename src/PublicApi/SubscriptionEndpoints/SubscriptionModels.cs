using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);

public sealed record Enrollment(SubscriptionDetails Subscription, bool Created);
