using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618
    private SavedPaymentMethod() { }
    #pragma warning restore CS8618

    public SavedPaymentMethod(string buyerId, string providerPaymentTokenId, string? brand, string? last4, string? expiry, string? cardholderName)
    {
        BuyerId = buyerId;
        ProviderPaymentTokenId = providerPaymentTokenId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public string Provider { get; private set; } = PaymentProviders.PayPal;
    public string ProviderPaymentTokenId { get; private set; }
    public string? Brand { get; private set; }
    public string? Last4 { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
