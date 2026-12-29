using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card the shopper vaulted at PayPal. Only the vault token id and display data are kept;
/// card number and security code are never stored.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
