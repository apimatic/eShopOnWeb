using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string shopperId,
        string payPalPaymentTokenId,
        string? alias,
        string? last4,
        string? brand,
        int? expiryMonth,
        int? expiryYear,
        DateTimeOffset createdAt)
    {
        ShopperId = shopperId;
        CardId = payPalPaymentTokenId;
        Alias = alias;
        Last4 = last4;
        Brand = brand;
        ExpiryMonth = expiryMonth;
        ExpiryYear = expiryYear;
        CreatedAt = createdAt;
    }

    public string ShopperId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault payment token id. Full card data is never stored.
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public int? ExpiryMonth { get; private set; }
    public int? ExpiryYear { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
