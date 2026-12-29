using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

/// <summary>A card a shopper vaulted at PayPal. Holds only the vault token and display-safe details.</summary>
public class SavedCard : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>PayPal's vault payment-token id.</summary>
    public string VaultTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
