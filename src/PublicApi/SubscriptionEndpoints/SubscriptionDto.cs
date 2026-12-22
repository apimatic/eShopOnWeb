using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One Maxio subscription as exposed by POST /api/subscriptions and GET /api/my-subscriptions —
/// plan, price, state and next billing date confirmed back to the shopper.
/// </summary>
public class SubscriptionDto
{
    public int Id { get; set; }

    /// <summary>The deterministic reference this app sent on enrollment.</summary>
    public string? Reference { get; set; }

    /// <summary>Provider state wire value (e.g. "active", "pending", "canceled").</summary>
    public string? State { get; set; }

    public string? ProductName { get; set; }

    public string? ProductHandle { get; set; }

    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    /// <summary>Billing interval unit wire value (e.g. "months").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>
    /// Next billing date: the provider's CurrentPeriodEndsAt ("when the next regularly scheduled
    /// attempted charge will occur"), falling back to NextAssessmentAt — the subscription model
    /// declares no separate next_billing_at field.
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public int? CustomerId { get; set; }
}