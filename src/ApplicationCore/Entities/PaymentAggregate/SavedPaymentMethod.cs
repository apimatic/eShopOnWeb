using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal. Only the vault id and display data are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    /// <summary>Public identifier handed to the shopper (not the PayPal vault id).</summary>
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>True once PayPal confirmed the vault token is gone.</summary>
    public bool RemoteDeleted { get; set; }
}
