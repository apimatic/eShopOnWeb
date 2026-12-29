using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card the shopper vaulted at PayPal. Only the PayPal vault token and a safe description are kept:
/// brand, last four digits and expiry. Never the card number, CVC or full details.
/// </summary>
public class SavedPaymentMethod
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
