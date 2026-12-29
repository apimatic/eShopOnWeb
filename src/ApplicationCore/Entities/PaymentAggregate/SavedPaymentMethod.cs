using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal. Holds only PayPal's vault id and a safe description.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string LastDigits { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? SaveKey { get; set; }
    public bool Deleted { get; set; }
    public bool RemovedFromPayPal { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
