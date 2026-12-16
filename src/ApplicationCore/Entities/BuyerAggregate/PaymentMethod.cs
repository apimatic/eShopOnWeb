using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public class PaymentMethod : BaseEntity
{
    public string OwnerId { get; private set; } = string.Empty;
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // PayPal vault payment-token id; full card data never stored locally
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(
        string ownerId,
        string vaultTokenId,
        string? last4,
        string? brand,
        string? expiry,
        string? cardholderName,
        string? alias)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ArgumentException("Owner id is required.", nameof(ownerId));
        }

        if (string.IsNullOrWhiteSpace(vaultTokenId))
        {
            throw new ArgumentException("Vault token id is required.", nameof(vaultTokenId));
        }

        OwnerId = ownerId;
        CardId = vaultTokenId;
        Last4 = last4;
        Brand = brand;
        Expiry = expiry;
        CardholderName = cardholderName;
        Alias = alias;
        CreatedAt = DateTimeOffset.UtcNow;
    }
}
