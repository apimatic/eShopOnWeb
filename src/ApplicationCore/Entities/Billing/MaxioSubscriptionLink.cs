using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Records that a buyer holds a Maxio subscription on a plan. The composite primary key
/// (buyer, plan handle) is the claim against subscribing twice to one plan.
/// </summary>
public class MaxioSubscriptionLink
{
    public string BuyerId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Reference sent to Maxio on create; used to find the subscription if the outcome is unknown.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
