namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Lifecycle of a duplicate-prevention claim row (customer profile or subscription claim).
/// Claimed rows that are never settled are re-settled or taken over once they age past
/// the staleness window enforced by the billing service.
/// </summary>
public enum SubscriptionClaimStatus
{
    Claimed = 0,
    Active = 1,
}