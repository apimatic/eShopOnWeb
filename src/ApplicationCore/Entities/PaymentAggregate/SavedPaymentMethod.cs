using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Ownership record for a card vaulted at PayPal. Holds only what is safe to show the shopper
/// (brand, last four digits, expiry) plus PayPal's token id. Never a card number or CVV.
/// </summary>
public class SavedPaymentMethod
{
    /// <summary>PayPal's vault token id; this is the paymentMethodId the API exposes.</summary>
    public string PaymentMethodId { get; set; } = string.Empty;
    public string BuyerId { get; set; } = string.Empty;
    public string VaultCustomerId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
