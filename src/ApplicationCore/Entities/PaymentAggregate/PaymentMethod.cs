using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }
#pragma warning restore CS8618

    public PaymentMethod(
        string buyerId,
        string providerTokenId,
        string cardBrand,
        string lastDigits,
        string expiry,
        string cardholderName)
    {
        BuyerId = buyerId;
        ProviderTokenId = providerTokenId;
        CardBrand = cardBrand;
        LastDigits = lastDigits;
        Expiry = expiry;
        CardholderName = cardholderName;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public string ProviderTokenId { get; private set; }
    public string CardBrand { get; private set; }
    public string LastDigits { get; private set; }
    public string Expiry { get; private set; }
    public string CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

