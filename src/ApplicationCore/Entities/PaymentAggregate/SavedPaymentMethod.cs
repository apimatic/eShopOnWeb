using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card a shopper vaulted at PayPal. Only the opaque PayPal vault id and a safe description are
/// stored; card number, CVC and holder details are never persisted.
/// </summary>
public class SavedPaymentMethod
{
    /// <summary>Public identifier of the saved card (opaque, not the PayPal vault id).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? Fingerprint { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
