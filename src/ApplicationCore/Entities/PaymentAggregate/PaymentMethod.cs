using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A card a shopper saved at PayPal. Only the PayPal vault id and the masked description PayPal
/// returned are kept — never the number, security code or full expiry details beyond month/year.
/// </summary>
public class PaymentMethod : BaseEntity, IAggregateRoot
{
    /// <summary>The identifier handed to callers (opaque, not the PayPal vault id).</summary>
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
