using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Ownership record + safe description of a card vaulted at PayPal. No card details.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string OwnerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps an eShop user to the PayPal customer their vaulted cards hang off.</summary>
public class PayPalCustomerLink : BaseEntity
{
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    /// <summary>Number of cards vaulted so far; part of the vault request key so a save after a delete is a new request.</summary>
    public int SaveCount { get; set; }
}
