using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;

/// <summary>
/// A shopper's saved card as the application knows it: the PayPal vault token id plus a safe description
/// (brand, last four digits, expiry month). The card number and security code live only in PayPal's vault.
/// This row is the ownership record: a shopper may only see, use or delete their own.
/// </summary>
public class SavedCard : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>PayPal vault payment-token id.</summary>
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string LastDigits { get; set; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string Expiry { get; set; } = string.Empty;
    public string? Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
