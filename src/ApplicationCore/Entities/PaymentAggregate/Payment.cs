using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment state PayPal owns for one eShop order: ids and statuses of the hold,
/// the capture and (via <see cref="Refunds"/>) the refunds. Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Random per-payment reference; keeps PayPal invoice ids / request ids unique across deployments sharing one merchant account.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N");
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Bumped after a terminal decline so a retry with another card is a new PayPal intent.</summary>
    public int PayAttempt { get; set; } = 1;
    public string? PaymentMethodId { get; set; }

    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public string KeyDigest { get; set; } = string.Empty;
    public string? RefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card. Only the PayPal vault token and display data are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string PublicId { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string FingerprintDigest { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps a shopper to the PayPal customer their vaulted cards hang off.</summary>
public class PayPalCustomer : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string MerchantCustomerId { get; set; } = Guid.NewGuid().ToString("N");
    public string? PayPalCustomerId { get; set; }
}
