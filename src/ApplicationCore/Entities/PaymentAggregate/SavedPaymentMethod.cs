using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal. Only the vault id and a safe description are stored.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalVaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsDeleted { get; set; }
}
