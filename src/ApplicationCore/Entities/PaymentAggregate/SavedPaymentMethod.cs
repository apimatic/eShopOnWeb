namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Ownership + safe description of a card vaulted at PayPal. Only the PayPal vault id and
/// brand / last digits / expiry are kept.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string PaymentMethodId { get; set; } = string.Empty;
    public string ClientKey { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}
