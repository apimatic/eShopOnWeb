using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>A card a shopper saved at the payment processor. Only the processor's vault id and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string UserId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
