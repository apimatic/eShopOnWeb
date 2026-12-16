using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    private PaymentMethod() { }

    public PaymentMethod(
        string buyerId,
        string paypalPaymentTokenId,
        string? brand,
        string? last4,
        string? expiry,
        string? cardholderName)
    {
        BuyerId = buyerId;
        CardId = paypalPaymentTokenId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = string.IsNullOrWhiteSpace(brand) && string.IsNullOrWhiteSpace(last4)
            ? "Saved card"
            : $"{brand ?? "Card"} ending {last4 ?? "****"}";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; } = string.Empty;
    public string? Alias { get; private set; }
    public string? CardId { get; private set; }
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
