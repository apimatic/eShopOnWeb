using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string buyerId,
        string providerTokenId,
        string brand,
        string last4,
        string expiry,
        string? cardholderName,
        string? alias)
    {
        BuyerId = buyerId;
        ProviderTokenId = providerTokenId;
        CardId = providerTokenId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = alias;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; } = string.Empty;
    public string ProviderTokenId { get; private set; } = string.Empty;
    public string Brand { get; private set; } = string.Empty;
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault token id; full card data is never stored
    public string? Last4 { get; private set; }
    public string Expiry { get; private set; } = string.Empty;
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
