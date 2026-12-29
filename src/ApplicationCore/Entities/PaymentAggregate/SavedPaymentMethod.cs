using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal for one shopper. Only the vault id and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string OwnerUserName { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
