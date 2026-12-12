namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Lifecycle of a local claim taken before a write to the billing provider.
/// </summary>
public enum BillingClaimState
{
    /// <summary>The claim row exists; the provider write is in flight (or the process died during it).</summary>
    Claimed = 0,

    /// <summary>The provider write may or may not have landed; it must be settled by re-reading the provider.</summary>
    Unknown = 1,

    /// <summary>The provider result is recorded on the row.</summary>
    Recorded = 2
}
