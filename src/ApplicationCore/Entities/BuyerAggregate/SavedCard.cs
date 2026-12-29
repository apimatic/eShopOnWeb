using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

/// <summary>
/// A card a shopper saved with the payment processor. Only the processor's opaque vault id and a masked
/// description are kept here; the card itself lives at PayPal.
/// </summary>
public class SavedCard : BaseEntity, IAggregateRoot
{
    public string OwnerId { get; private set; } = string.Empty;
    /// <summary>The PayPal vault id; this is the public paymentMethodId.</summary>
    public string PaymentMethodId { get; private set; } = string.Empty;
    public string? Brand { get; private set; }
    public string? Last4 { get; private set; }
    public string? Expiry { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;

    private SavedCard() { }

    public SavedCard(string ownerId, string paymentMethodId, string? brand, string? last4, string? expiry)
    {
        Guard.Against.NullOrEmpty(ownerId, nameof(ownerId));
        Guard.Against.NullOrEmpty(paymentMethodId, nameof(paymentMethodId));
        OwnerId = ownerId;
        PaymentMethodId = paymentMethodId;
        Brand = brand;
        Last4 = last4;
        Expiry = expiry;
    }
}
