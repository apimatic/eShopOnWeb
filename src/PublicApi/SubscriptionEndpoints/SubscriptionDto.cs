using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription exposed by the eShopOnWeb API (backed by a Maxio subscription).
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state, e.g. "active", "trialing", "past_due", "canceled".</summary>
    public string? State { get; set; }

    public long? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }

    /// <summary>Recurring price of the subscribed plan in cents.</summary>
    public long? ProductPriceInCents { get; set; }

    public string? FormattedProductPrice { get; set; }

    public string? Currency { get; set; }

    public long? CustomerId { get; set; }
    public string? CustomerEmail { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>End of the current billing period — when the next scheduled charge occurs.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>Next billing date: when payment will be (re)attempted.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }
}