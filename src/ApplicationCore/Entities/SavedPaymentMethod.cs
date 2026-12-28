using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>A card a shopper vaulted at PayPal. Only the PayPal token id and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    /// <summary>PayPal vault payment-token id.</summary>
    public string PaymentMethodId { get; set; } = string.Empty;
    public string OwnerUserName { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Links a shopper to the PayPal vault customer id PayPal generated for them.</summary>
public class PayPalCustomerLink : BaseEntity
{
    public string OwnerUserName { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
}
