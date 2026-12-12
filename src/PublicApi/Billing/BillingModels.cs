using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A plan the shopper can subscribe to (a Maxio product in the configured product family).</summary>
public class SubscriptionPlanDto
{
    /// <summary>Stable identifier to subscribe with (the Maxio product handle).</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    /// <summary>Billing every <see cref="Interval"/> <see cref="IntervalUnit"/>s (e.g. 1 month).</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>Whether Maxio requires a payment method to subscribe; null when Maxio did not say.</summary>
    public bool? RequiresPaymentMethod { get; set; }
}

/// <summary>A shopper's subscription as Maxio (the billing system of record) reports it.</summary>
public class SubscriptionDto
{
    public int? SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>Maxio subscription state, e.g. <c>active</c>.</summary>
    public string? State { get; set; }
    /// <summary>When Maxio will next bill the subscription.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>The plans on offer. <see cref="Truncated"/> is true when the list was cut at the page cap.</summary>
public record PlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

/// <summary>Result of a subscribe request. <see cref="Created"/> is false when the shopper already had this plan.</summary>
public record SubscribeOutcome(SubscriptionDto Subscription, bool Created);
