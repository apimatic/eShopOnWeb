using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

public enum PaymentMethodStatus
{
    Active = 0,
    /// <summary>Removal requested; no longer listed or usable, PayPal deletion not yet confirmed.</summary>
    Deleting = 1,
    Deleted = 2
}

/// <summary>
/// A saved card. The card itself lives in the PayPal vault; this app keeps only the vault token id and
/// what the shopper needs to recognise the card (brand, last digits, expiry).
/// </summary>
public class PaymentMethod : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string cardId, string? brand, string? last4, string? expiry, string? alias, DateTimeOffset now)
    {
        CardId = cardId;
        CardBrand = brand;
        Last4 = last4;
        Expiry = expiry;
        Alias = alias;
        Status = PaymentMethodStatus.Active;
        CreatedAt = now;
    }

    public string? Alias { get; private set; }
    public string? CardId { get; private set; } // actual card data must be stored in a PCI compliant system — here the PayPal vault token id
    public string? Last4 { get; private set; }
    public string? CardBrand { get; private set; }
    /// <summary>Card expiry as PayPal reports it (YYYY-MM).</summary>
    public string? Expiry { get; private set; }
    public PaymentMethodStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public void MarkDeleting() => Status = PaymentMethodStatus.Deleting;

    public void MarkDeleted(DateTimeOffset now)
    {
        Status = PaymentMethodStatus.Deleted;
        DeletedAt = now;
    }

    public void Reactivate() => Status = PaymentMethodStatus.Active;
}
