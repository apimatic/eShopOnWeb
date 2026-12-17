using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    private SavedPaymentMethod()
    {
        OwnerId = string.Empty;
        PayPalPaymentTokenId = string.Empty;
    }

    public SavedPaymentMethod(
        string ownerId,
        string payPalPaymentTokenId,
        string? brand,
        string? last4,
        string? expiry,
        string? cardholderName)
    {
        OwnerId = ownerId;
        PayPalPaymentTokenId = payPalPaymentTokenId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string OwnerId { get; private set; }
    public string PayPalPaymentTokenId { get; private set; }
    public string? Brand { get; private set; }
    public string? Last4 { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
