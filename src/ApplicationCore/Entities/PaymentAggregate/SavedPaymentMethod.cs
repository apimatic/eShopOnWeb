using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A card the shopper vaulted at PayPal. Only the vault id and a safe description are kept.</summary>
public class SavedPaymentMethod
{
    /// <summary>Opaque id handed to the shopper.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalVaultId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Soft delete: a deleted card is never listed or usable, even if the vault removal is still being retried.</summary>
    public bool Deleted { get; set; }
    public bool RemoteDeleted { get; set; }
}

/// <summary>
/// A claim on one payment operation. The primary key is the claim key, so the store itself refuses a
/// second claim on the same operation; this is what makes a double-click harmless.
/// </summary>
public class PaymentOperationClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>Claimed (in flight), Unknown (outcome not settled) or Done.</summary>
    public string State { get; set; } = "Claimed";
    public string? PayPalRequestId { get; set; }
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
