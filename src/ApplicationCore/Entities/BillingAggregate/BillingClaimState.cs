namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimState
{
    /// <summary>The claim is held and the provider write has not been confirmed yet.</summary>
    Pending = 0,

    /// <summary>The provider holds the record; <see cref="BillingClaim.ProviderId"/> is its id.</summary>
    Completed = 1,

    /// <summary>
    /// The write was sent but its outcome could not be established (connection lost, timeout, unreadable reply).
    /// It is NOT a failure: the next request for the same reference settles it by re-reading the provider.
    /// </summary>
    Unknown = 2
}
