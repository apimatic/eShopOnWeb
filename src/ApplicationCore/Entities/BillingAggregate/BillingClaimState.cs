namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimState
{
    /// <summary>A request is working on the write.</summary>
    InProgress = 0,

    /// <summary>The write was sent but the provider could not confirm whether it took effect.</summary>
    Unknown = 1,

    /// <summary>The provider holds the result.</summary>
    Completed = 2
}
