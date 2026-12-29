namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Maps a shopper to the customer record PayPal keeps for their vaulted cards.</summary>
public class ShopperVaultCustomer
{
    public string OwnerId { get; set; } = string.Empty;
    /// <summary>Opaque per-shopper key we generate (7..36 chars of [0-9a-zA-Z_-]).</summary>
    public string MerchantCustomerId { get; set; } = string.Empty;
    /// <summary>PayPal's own customer id, known after the first vault.</summary>
    public string? PayPalCustomerId { get; set; }
}
