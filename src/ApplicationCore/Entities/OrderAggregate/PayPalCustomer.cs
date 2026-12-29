namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Maps a shopper to the payment processor's customer id under which their cards are vaulted.</summary>
public class PayPalCustomer : BaseEntity
{
    public string UserId { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
}
