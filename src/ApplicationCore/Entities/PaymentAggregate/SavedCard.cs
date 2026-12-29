using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card a shopper vaulted at PayPal. Only the vault token and what is needed to recognise the card
/// (brand, last four, expiry) is kept - never the number, CVC or holder details.
/// </summary>
public class SavedCard : BaseEntity
{
    /// <summary>Public identifier of the saved card (the API's paymentMethodId).</summary>
    public string PaymentMethodId { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    public string? VaultCustomerId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
