using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity
{
    private PaymentMethod()
    {
        BuyerId = string.Empty;
    }

    public PaymentMethod(
        string buyerId,
        string cardId,
        string? last4,
        string? brand,
        string? expiry,
        string? cardholderName,
        string? alias = null)
    {
        BuyerId = buyerId;
        CardId = cardId;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = alias;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault payment token ID, never full card data
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void UpdateAlias(string? alias)
    {
        Alias = alias;
    }
}
