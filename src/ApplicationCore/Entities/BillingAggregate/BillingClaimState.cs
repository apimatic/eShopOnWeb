namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimState
{
    /// <summary>The write is being performed.</summary>
    Pending = 0,

    /// <summary>The write was sent but its outcome could not be established; the next attempt settles it.</summary>
    Unknown = 1,

    /// <summary>The provider holds the resource.</summary>
    Completed = 2
}
