using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's subscription, as recorded by Maxio.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio's system-assigned subscription id.</summary>
    public long Id { get; set; }

    /// <summary>Maxio subscription state: active, trialing, past_due, canceled, expired, ...</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>True while the subscription is a live billing relationship.</summary>
    public bool IsActive { get; set; }

    /// <summary>Handle of the subscribed plan.</summary>
    public string PlanHandle { get; set; } = string.Empty;

    public string? PlanName { get; set; }

    /// <summary>Recurring amount in the smallest currency unit (cents).</summary>
    public long AmountInCents { get; set; }

    public string? Currency { get; set; }

    /// <summary>The date the shopper is billed next.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}