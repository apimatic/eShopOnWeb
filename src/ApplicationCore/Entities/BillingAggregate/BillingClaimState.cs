namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimState
{
    /// <summary>A caller is performing the write now.</summary>
    Pending = 1,

    /// <summary>The provider confirmed the write.</summary>
    Completed = 2,

    /// <summary>The write may or may not have reached the provider; it still has to be settled.</summary>
    Unknown = 3
}
