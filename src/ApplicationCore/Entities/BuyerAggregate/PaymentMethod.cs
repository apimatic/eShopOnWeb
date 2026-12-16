using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string ownerId, string payPalTokenId, string brand, string last4, string expiry,
        string? cardholderName, string? payPalCustomerId, DateTimeOffset createdAt)
    {
        OwnerId = ownerId;
        PayPalTokenId = payPalTokenId;
        CardId = payPalTokenId;
        Brand = brand;
        Alias = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        PayPalCustomerId = payPalCustomerId;
        CreatedAt = createdAt;
    }

    public string OwnerId { get; private set; } = string.Empty;
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // token reference only; actual card data is held by PayPal
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public string? PayPalCustomerId { get; private set; }
    public string PayPalTokenId { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
}
