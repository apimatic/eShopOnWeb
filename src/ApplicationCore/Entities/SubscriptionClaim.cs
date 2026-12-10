using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim a shopper holds on a plan. The (CustomerReference, PlanHandle) primary key refuses a second
/// concurrent subscribe to the same plan before Maxio is called.
/// </summary>
public class SubscriptionClaim
{
    public string CustomerReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public Guid ClaimId { get; set; } = Guid.NewGuid();
    public int? MaxioSubscriptionId { get; set; }
}
