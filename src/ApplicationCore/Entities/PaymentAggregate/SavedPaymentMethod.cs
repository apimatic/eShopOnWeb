using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card a shopper vaulted at PayPal. Only the PayPal token and a safe description (brand, last digits,
/// expiry) are kept; full card details never reach the application database.
/// </summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string UserId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
