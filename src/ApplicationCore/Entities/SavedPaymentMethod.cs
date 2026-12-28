using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A card a shopper vaulted at PayPal. Only the PayPal vault id and a safe description are kept.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps a shopper to the PayPal customer their vaulted cards hang off.</summary>
public class PayPalCustomer : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
}
