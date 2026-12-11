using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Claim + mapping: (eShopOnWeb user, plan) -> Maxio subscription. The composite primary key is the
/// duplicate guard; the row is inserted BEFORE the Maxio call.
/// </summary>
public class MaxioSubscriptionLink
{
    public const string Claiming = "Claiming";
    public const string Active = "Active";
    public const string Unknown = "Unknown";

    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Sent to Maxio as the subscription reference; used to find the subscription after an unknown outcome.</summary>
    public Guid ClaimId { get; set; } = Guid.NewGuid();
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = Claiming;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
