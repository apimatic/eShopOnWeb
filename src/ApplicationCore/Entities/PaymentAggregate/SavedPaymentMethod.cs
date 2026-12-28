using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card vaulted at PayPal for a shopper. Only the vault token and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    /// <summary>Public id handed to callers (not the PayPal token).</summary>
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    /// <summary>PayPal's own customer id the token is vaulted under (needed to list a customer's tokens).</summary>
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }      // YYYY-MM
    public string? CardholderName { get; set; }
    /// <summary>Optional caller idempotency key for the save.</summary>
    public string? ClientKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
