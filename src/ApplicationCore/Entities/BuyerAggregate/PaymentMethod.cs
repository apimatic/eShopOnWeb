using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

/// <summary>
/// A card the shopper saved. Only a reference to the card held by the payment provider's vault is kept here,
/// plus what a shopper needs to recognise it — never the card number or security code.
/// </summary>
public class PaymentMethod : BaseEntity
{
    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // the provider's vault token id; actual card data lives in the provider's PCI-compliant vault
    public string? Last4 { get; private set; }
    public string? Brand { get; private set; }
    public string? Expiry { get; private set; } // YYYY-MM
    public PaymentMethodStatus Status { get; private set; }
    public string? ProviderRequestId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    internal PaymentMethod(string lastDigits, string expiry, string providerRequestId)
    {
        Guard.Against.NullOrEmpty(providerRequestId, nameof(providerRequestId));
        Last4 = lastDigits;
        Expiry = expiry;
        ProviderRequestId = providerRequestId;
        Status = PaymentMethodStatus.Pending;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public void Activate(string vaultTokenId, string? brand, string? lastDigits, string? expiry)
    {
        Guard.Against.NullOrEmpty(vaultTokenId, nameof(vaultTokenId));
        CardId = vaultTokenId;
        Brand = brand ?? Brand;
        Last4 = lastDigits ?? Last4;
        Expiry = expiry ?? Expiry;
        Alias = $"{Brand ?? "Card"} ending {Last4}";
        Status = PaymentMethodStatus.Active;
    }

    public void MarkDeleting()
    {
        if (Status != PaymentMethodStatus.Active)
        {
            throw new InvalidOperationException($"Payment method {Id} is {Status} and cannot be deleted.");
        }
        Status = PaymentMethodStatus.Deleting;
    }

    public void RestoreActive()
    {
        if (Status == PaymentMethodStatus.Deleting) Status = PaymentMethodStatus.Active;
    }

    public void MarkDeleted()
    {
        Status = PaymentMethodStatus.Deleted;
        DeletedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed() => Status = PaymentMethodStatus.Failed;
}
