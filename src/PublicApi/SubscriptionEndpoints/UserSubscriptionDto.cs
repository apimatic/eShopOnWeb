using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription held by the authenticated shopper in Maxio.
/// </summary>
public class UserSubscriptionDto
{
    /// <summary>
    /// Maxio subscription id.
    /// </summary>
    public int SubscriptionId { get; set; }

    /// <summary>
    /// Subscription state (e.g. "active", "trialing", "canceled", "expired",
    /// "awaiting_signup").
    /// </summary>
    public string State { get; set; } = string.Empty;

    public string? Reference { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>
    /// Date the next charge is assessed (Maxio "next assessment"/billing date).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public SubscriptionPlanDto Plan { get; set; } = new();
}