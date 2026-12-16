using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault token id; never raw card data
    public string? Last4 { get; private set; }
    public string? OwnerId { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string ownerId, string cardId, string? last4, string? brand, string? expiry, string? cardholderName)
    {
        Guard.Against.NullOrEmpty(ownerId, nameof(ownerId));
        Guard.Against.NullOrEmpty(cardId, nameof(cardId));

        OwnerId = ownerId;
        CardId = cardId;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = string.IsNullOrWhiteSpace(brand) ? $"Card ending {last4}" : $"{brand} ending {last4}";
        CreatedAt = DateTimeOffset.UtcNow;
    }
}
