using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);

public sealed record SubscriptionPlanDto(
    string Handle, string Name, string? Description, long PriceInCents, int Interval, string IntervalUnit,
    string? Currency = null);

public sealed record SubscriptionDto(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    string? State, DateTimeOffset? NextBillingDate);

public sealed record EnrollmentResult(SubscriptionDto Subscription, bool Created);
