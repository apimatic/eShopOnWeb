using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

public sealed class CreateSubscriptionRequest
{
    [Required]
    [StringLength(255)]
    public string? PlanHandle { get; init; }
}

public sealed record SubscriptionDetails(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record ListMySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);
