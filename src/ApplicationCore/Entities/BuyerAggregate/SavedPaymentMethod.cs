using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

/// <summary>
/// A card a shopper vaulted with PayPal. Only the PayPal vault token id and a safe description are kept —
/// never the card number, expiry-with-number or security code.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
#pragma warning disable CS8618 // Required by Entity Framework
    private SavedPaymentMethod() { }

    public SavedPaymentMethod(string buyerId, string vaultId, string? brand, string? lastDigits, string? expiry, string? nameOnCard)
    {
        BuyerId = buyerId;
        VaultId = vaultId;
        Brand = brand;
        LastDigits = lastDigits;
        Expiry = expiry;
        NameOnCard = nameOnCard;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    /// <summary>PayPal vault payment-token id; this is also the public paymentMethodId.</summary>
    public string VaultId { get; private set; }
    public string? Brand { get; private set; }
    public string? LastDigits { get; private set; }
    public string? Expiry { get; private set; }
    public string? NameOnCard { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
