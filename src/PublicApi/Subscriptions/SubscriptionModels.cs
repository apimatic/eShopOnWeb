using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod);

public sealed record SubscriptionDetails(long Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

public sealed class SubscribeRequest
{
    [Required]
    public string PlanHandle { get; init; } = string.Empty;
}
