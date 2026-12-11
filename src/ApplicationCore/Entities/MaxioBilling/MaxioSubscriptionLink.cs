namespace Microsoft.eShopWeb.ApplicationCore.Entities.MaxioBilling;

/// <summary>
/// Claim + link between an eShop user and a Maxio subscription to one plan. The composite primary key
/// (UserId, PlanHandle) is the claim, written before the Maxio CreateSubscription call.
/// </summary>
public class MaxioSubscriptionLink
{
    public const string PENDING = "Pending";
    public const string ACTIVE = "Active";

    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Reference sent to Maxio as subscription.reference; used to reconcile unknown outcomes.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = PENDING;
}
