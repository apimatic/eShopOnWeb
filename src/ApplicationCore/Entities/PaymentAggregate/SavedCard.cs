using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal for a shopper. Only the vault id and a safe description are kept - never card details.</summary>
public class SavedCard : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
