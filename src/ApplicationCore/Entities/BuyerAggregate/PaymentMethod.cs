using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string buyerId,
        string providerTokenId,
        string? last4,
        string? brand,
        string? expiry,
        string? cardholderName,
        string? payPalCustomerId)
    {
        BuyerId = buyerId;
        CardId = providerTokenId;
        Alias = brand;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        PayPalCustomerId = payPalCustomerId;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault payment token id; full card data never stored here
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public string? PayPalCustomerId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
