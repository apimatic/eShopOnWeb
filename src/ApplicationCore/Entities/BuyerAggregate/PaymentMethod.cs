using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

/// <summary>
/// A card the buyer saved for later orders. The card itself lives in the payment provider's vault;
/// this only keeps the vault reference and what the shopper needs to recognise the card.
/// </summary>
public class PaymentMethod : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string cardId, string? alias, string? brand, string? last4, string? expiry, DateTimeOffset createdAt)
    {
        Guard.Against.NullOrWhiteSpace(cardId, nameof(cardId));
        CardId = cardId;
        Alias = alias;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
        CreatedAt = createdAt;
    }

    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // actual card data must be stored in a PCI compliant system, like Stripe
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }

    /// <summary>Card expiry as YYYY-MM.</summary>
    public string? Expiry { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Set while the card is being removed from the provider's vault; a removing card is hidden and unusable.</summary>
    public DateTimeOffset? RemovalRequestedAt { get; private set; }

    public bool IsUsable => RemovalRequestedAt is null;

    public void MarkRemovalRequested(DateTimeOffset at) => RemovalRequestedAt ??= at;

    public void CancelRemoval() => RemovalRequestedAt = null;
}
