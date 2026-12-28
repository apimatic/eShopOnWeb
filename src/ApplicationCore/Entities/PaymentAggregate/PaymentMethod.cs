using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card vaulted at PayPal for one shopper. Only the PayPal vault token and display-safe card facts are kept.
/// </summary>
public class PaymentMethod : BaseEntity, IAggregateRoot
{
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string MerchantCustomerId { get; set; } = string.Empty;
    /// <summary>Hash of last4 + expiry, used only to make repeated saves of one card converge.</summary>
    public string Fingerprint { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? HolderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
