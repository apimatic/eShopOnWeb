using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card a shopper vaulted at PayPal. Only the vault token and safe display data are kept.</summary>
public class SavedCard : BaseEntity, IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private SavedCard() { }
#pragma warning restore CS8618

    public SavedCard(string buyerId, string vaultTokenId, string? brand, string? lastDigits, string? expiry, string? nameOnCard)
    {
        PublicId = Guid.NewGuid().ToString("N");
        BuyerId = buyerId;
        VaultTokenId = vaultTokenId;
        Brand = brand;
        LastDigits = lastDigits;
        Expiry = expiry;
        NameOnCard = nameOnCard;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string PublicId { get; private set; }
    public string BuyerId { get; private set; }
    public string VaultTokenId { get; private set; }
    public string? Brand { get; private set; }
    public string? LastDigits { get; private set; }
    public string? Expiry { get; private set; }
    public string? NameOnCard { get; private set; }
    public bool IsRemoved { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
