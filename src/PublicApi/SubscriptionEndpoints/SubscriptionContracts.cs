using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(
    long Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string Currency,
    string State,
    DateTimeOffset? NextBillingAt);

public sealed record ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record ListMySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

public sealed class CreateSubscriptionRequest : BaseRequest
{
    [Required]
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed record CreateSubscriptionResponse(SubscriptionDetails Subscription);
