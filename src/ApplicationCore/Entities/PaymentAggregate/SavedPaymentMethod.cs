using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class SavedPaymentMethod : BaseEntity
{
    public string ShopperId { get; set; } = string.Empty;
    public string PayPalPaymentTokenId { get; set; } = string.Empty;
    public string Brand { get; set; } = "UNKNOWN";
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
