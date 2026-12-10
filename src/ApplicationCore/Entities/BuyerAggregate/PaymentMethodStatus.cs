namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public enum PaymentMethodStatus
{
    /// <summary>Being vaulted at the provider; outcome not yet known.</summary>
    Pending = 0,
    /// <summary>Vaulted and usable to pay.</summary>
    Active = 1,
    /// <summary>Removal from the provider's vault is in progress; not usable to pay.</summary>
    Deleting = 2,
    /// <summary>Removed; never listed and never usable again.</summary>
    Deleted = 3,
    /// <summary>The provider did not vault the card.</summary>
    Failed = 4
}
