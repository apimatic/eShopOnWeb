using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;

/// <summary>
/// A card a shopper saved for reuse. The card itself lives in PayPal's vault; this row holds only PayPal's token
/// for it, the owner, and what the shopper needs to recognise it (brand, last digits, expiry).
/// </summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SavedPaymentMethod() { }

    public SavedPaymentMethod(string buyerId, string providerTokenId, string? providerCustomerId, string? brand,
        string? lastDigits, string? expiry, DateTimeOffset createdAt)
    {
        Guard.Against.NullOrEmpty(buyerId, nameof(buyerId));
        Guard.Against.NullOrEmpty(providerTokenId, nameof(providerTokenId));

        BuyerId = buyerId;
        ProviderTokenId = providerTokenId;
        ProviderCustomerId = providerCustomerId;
        Brand = brand;
        LastDigits = lastDigits;
        Expiry = expiry;
        CreatedAt = createdAt;
    }

    public string BuyerId { get; private set; }

    /// <summary>PayPal vault payment-token id (used as <c>vault_id</c> when paying).</summary>
    public string ProviderTokenId { get; private set; }

    /// <summary>PayPal's customer id the token was vaulted under.</summary>
    public string? ProviderCustomerId { get; private set; }

    public string? Brand { get; private set; }

    public string? LastDigits { get; private set; }

    /// <summary><c>YYYY-MM</c>.</summary>
    public string? Expiry { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Set when the shopper removed the card; a removed card is never listed nor usable to pay.</summary>
    public DateTimeOffset? DeletedAt { get; private set; }

    /// <summary>The card was removed here but PayPal's vault copy could not be deleted yet; a repeat DELETE retries.</summary>
    public bool ProviderDeletionPending { get; private set; }

    public bool IsDeleted => DeletedAt is not null;

    public void MarkDeleted(DateTimeOffset now)
    {
        DeletedAt ??= now;
        ProviderDeletionPending = true;
    }

    public void MarkProviderDeleted()
    {
        ProviderDeletionPending = false;
    }
}
