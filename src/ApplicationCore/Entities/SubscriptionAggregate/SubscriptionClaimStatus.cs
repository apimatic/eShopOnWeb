namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>A request is currently writing to the billing provider.</summary>
    InProgress = 0,

    /// <summary>The last attempt ended without confirming what the billing provider did.</summary>
    Unknown = 1,

    /// <summary>Free to be taken.</summary>
    Settled = 2
}
