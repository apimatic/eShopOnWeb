namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Lifecycle of a claim taken before a write to the billing provider.
/// </summary>
public enum BillingClaimStatus
{
    /// <summary>A caller holds the claim and is talking to the billing provider right now.</summary>
    Pending = 0,

    /// <summary>The provider confirmed the write and its id is stored on the claim.</summary>
    Completed = 1,

    /// <summary>
    /// The write was sent but its outcome could not be confirmed (connection lost, timeout, 5xx).
    /// The next caller re-reads the provider by the claim's reference before it writes again.
    /// </summary>
    Unknown = 2,
}
