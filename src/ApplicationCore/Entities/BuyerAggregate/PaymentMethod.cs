using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    public string? Alias { get; private set; }
    public string? CardId { get; private set; }
    public string? Last4 { get; private set; }
    public string OwnerId { get; private set; } = string.Empty;
    public string ProviderTokenId { get; private set; } = string.Empty;
    public string? Brand { get; private set; }
    public string? CardholderName { get; private set; }
    public int? ExpiryMonth { get; private set; }
    public int? ExpiryYear { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string ownerId,
        string providerTokenId,
        string? brand,
        string? last4,
        string? cardholderName,
        int? expiryMonth,
        int? expiryYear)
    {
        Guard.Against.NullOrEmpty(ownerId, nameof(ownerId));
        Guard.Against.NullOrEmpty(providerTokenId, nameof(providerTokenId));

        OwnerId = ownerId;
        ProviderTokenId = providerTokenId;
        CardId = providerTokenId;
        Brand = brand;
        Last4 = last4;
        CardholderName = cardholderName;
        ExpiryMonth = expiryMonth;
        ExpiryYear = expiryYear;
        CreatedAt = DateTimeOffset.UtcNow;
    }
}
