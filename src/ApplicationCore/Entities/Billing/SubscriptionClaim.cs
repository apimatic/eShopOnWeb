using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A claim on "this customer is subscribing to this plan right now". The composite primary key
/// (CustomerReference, PlanHandle) is what refuses the second concurrent request.
/// </summary>
public class SubscriptionClaim
{
    public string CustomerReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}
