using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal for a shopper. Only the vault token id and display data are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    /// <summary>Caller-supplied (or generated) key that makes saving the same card request idempotent.</summary>
    public string ClientKey { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
