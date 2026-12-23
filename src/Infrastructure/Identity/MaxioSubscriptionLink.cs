using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable claim and mapping for an eShop user's single subscription enrollment.
/// </summary>
public class MaxioSubscriptionLink
{
    public string UserId { get; set; } = string.Empty;

    public string SubscriptionReference { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public int? SubscriptionId { get; set; }

    public string State { get; set; } = MaxioLinkState.Reserved;

    public Guid ConcurrencyToken { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
