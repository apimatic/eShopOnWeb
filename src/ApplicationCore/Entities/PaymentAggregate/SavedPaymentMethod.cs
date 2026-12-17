using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SavedPaymentMethod() { }

    public SavedPaymentMethod(string buyerId,
        string provider,
        string vaultId,
        string? paypalCustomerId,
        string cardholderName,
        string brand,
        string lastDigits,
        string expiry,
        string? cardType)
    {
        BuyerId = buyerId;
        Provider = provider;
        VaultId = vaultId;
        PayPalCustomerId = paypalCustomerId;
        CardholderName = cardholderName;
        Brand = brand;
        LastDigits = lastDigits;
        Expiry = expiry;
        CardType = cardType;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public string Provider { get; private set; }
    public string VaultId { get; private set; }
    public string? PayPalCustomerId { get; private set; }
    public string CardholderName { get; private set; }
    public string Brand { get; private set; }
    public string LastDigits { get; private set; }
    public string Expiry { get; private set; }
    public string? CardType { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
