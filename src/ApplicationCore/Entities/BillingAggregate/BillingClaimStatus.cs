namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimStatus
{
    /// <summary>A request owns the write and may be talking to the billing provider right now.</summary>
    Pending = 0,

    /// <summary>The provider confirmed the write; <see cref="BillingClaim.ProviderId"/> is set.</summary>
    Completed = 1,

    /// <summary>The write was sent but its outcome could not be established. Settled by a later request.</summary>
    Unknown = 2
}
