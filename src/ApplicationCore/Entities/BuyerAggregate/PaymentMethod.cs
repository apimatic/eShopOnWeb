using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; private set; }
    public string? Alias { get; private set; }
    public string? CardId { get; private set; }
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public string PaymentTokenId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public bool IsDeleted { get; private set; }

    #pragma warning disable CS8618
    private PaymentMethod() { }

    public PaymentMethod(string buyerId,
        string paymentTokenId,
        string? last4,
        string? brand,
        string? expiry,
        string? cardholderName,
        string? alias,
        DateTimeOffset createdAt)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        Guard.Against.NullOrWhiteSpace(paymentTokenId, nameof(paymentTokenId));
        BuyerId = buyerId;
        PaymentTokenId = paymentTokenId;
        CardId = paymentTokenId;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = alias;
        CreatedAt = createdAt;
    }

    public void MarkDeleted()
    {
        IsDeleted = true;
    }
}
