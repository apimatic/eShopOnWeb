using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity, IAggregateRoot
{
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault token ID; never raw card data
    public string? Last4 { get; private set; }
    public string? OwnerId { get; private set; }
    public string? Provider { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardHolderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string ownerId,
        string providerTokenId,
        string? brand,
        string? last4,
        string? expiry,
        string? cardHolderName,
        string? alias = null)
    {
        Guard.Against.NullOrWhiteSpace(ownerId, nameof(ownerId));
        Guard.Against.NullOrWhiteSpace(providerTokenId, nameof(providerTokenId));

        OwnerId = ownerId;
        CardId = providerTokenId;
        Provider = "PayPal";
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CardHolderName = cardHolderName;
        Alias = alias ?? BuildAlias(brand, last4);
        CreatedAt = DateTimeOffset.UtcNow;
    }

    private static string BuildAlias(string? brand, string? last4)
    {
        if (string.IsNullOrWhiteSpace(brand) && string.IsNullOrWhiteSpace(last4)) return "Saved card";
        if (string.IsNullOrWhiteSpace(last4)) return brand!;
        return string.IsNullOrWhiteSpace(brand) ? $"•••• {last4}" : $"{brand} •••• {last4}";
    }
}
