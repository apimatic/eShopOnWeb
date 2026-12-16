using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity
{
    private PaymentMethod() { }

    public PaymentMethod(
        string ownerId,
        string vaultId,
        string? alias,
        string? last4,
        string? brand,
        string? expiry,
        string? cardholderName)
    {
        OwnerId = ownerId;
        CardId = vaultId;
        Alias = alias;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string? OwnerId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault payment token id; full card data never stored
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
