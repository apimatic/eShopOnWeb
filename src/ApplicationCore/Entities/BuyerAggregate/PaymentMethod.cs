using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string ownerId, string cardId, string last4, string? brand, string? expiry, string? cardType = null, string? alias = null)
    {
        OwnerId = ownerId;
        CardId = cardId;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardType = cardType;
        Alias = alias;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string OwnerId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault token ID; full card data is never stored
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardType { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
}
