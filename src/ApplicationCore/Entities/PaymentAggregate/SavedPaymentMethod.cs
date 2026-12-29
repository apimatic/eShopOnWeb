using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal. Stores only the vault reference and display data - never the card number or CVV.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string OwnerBuyerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    public string MerchantCustomerId { get; set; } = string.Empty;
    public string? PaypalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
