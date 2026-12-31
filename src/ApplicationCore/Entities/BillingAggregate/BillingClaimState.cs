namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimState
{
    /// <summary>The owner of the claim is calling the provider.</summary>
    InProgress = 0,
    /// <summary>The provider may or may not have acted; the outcome still has to be looked up.</summary>
    Unknown = 1,
    /// <summary>The provider confirmed the write.</summary>
    Completed = 2
}
