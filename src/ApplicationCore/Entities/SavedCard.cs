using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A card a shopper saved with the payment processor. Only the processor's vault reference and a
/// safe description are stored here — never the card number, security code or holder name.
/// </summary>
public class SavedCard : BaseEntity
{
    public string PaymentMethodId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;

    /// <summary>The processor's own customer reference the vault listed this card under (not secret).</summary>
    public string ProcessorCustomerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
