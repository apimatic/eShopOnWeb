using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal for a shopper. Only the PayPal token id and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>PayPal vault payment-token id (the paymentMethodId exposed by the API).</summary>
    public string PaymentTokenId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps a shopper to their PayPal vault customer id (PayPal generates it on first save).</summary>
public class ShopperVaultCustomer : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
}
