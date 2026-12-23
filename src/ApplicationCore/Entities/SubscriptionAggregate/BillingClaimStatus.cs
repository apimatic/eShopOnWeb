namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingClaimStatus
{
    /// <summary>A request is currently working on this write.</summary>
    Pending = 0,

    /// <summary>The write was sent but the provider's answer was lost.</summary>
    Unknown = 1
}
