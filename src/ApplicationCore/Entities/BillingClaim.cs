using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// In-flight claim on a "subscribe" request. Primary key (UserName, PlanHandle): the store refuses a second concurrent claim.
/// </summary>
public class SubscriptionClaim
{
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Per-attempt reference sent to Maxio as the subscription reference; used to reconcile unknown outcomes.</summary>
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// In-flight claim on a "create plan" request. Primary key (BrandId, NormalizedName).
/// </summary>
public class PlanClaim
{
    public int BrandId { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; } = DateTimeOffset.UtcNow;
}
