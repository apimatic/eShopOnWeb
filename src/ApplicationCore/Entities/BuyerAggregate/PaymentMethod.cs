using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string shopperId,
        string provider,
        string providerTokenId,
        string? brand,
        string? last4,
        string? expiry,
        string? cardholderName,
        string? payPalCustomerId,
        DateTimeOffset createdAt)
    {
        Guard.Against.NullOrEmpty(shopperId, nameof(shopperId));
        Guard.Against.NullOrEmpty(providerTokenId, nameof(providerTokenId));

        ShopperId = shopperId;
        Provider = provider;
        CardId = providerTokenId;
        ProviderTokenId = providerTokenId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardholderName = cardholderName;
        PayPalCustomerId = payPalCustomerId;
        CreatedAt = createdAt;
        Alias = string.IsNullOrWhiteSpace(brand)
            ? $"Card ending {last4}"
            : $"{brand} ending {last4}";
    }

    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault token ID (PCI compliant token reference)
    public string? Last4 { get; private set; }
    public string ShopperId { get; private set; }
    public string Provider { get; private set; } = "PayPal";
    public string ProviderTokenId { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public string? PayPalCustomerId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

