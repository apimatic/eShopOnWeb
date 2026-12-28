using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A card a shopper vaulted at PayPal. Only the PayPal vault token id and a safe description are kept
/// locally; the card number and security code are never stored.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
