using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of an order's payment. The order itself carries no payment state.</summary>
public enum OrderPaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Fulfilled = 2,
    PartiallyRefunded = 3,
    Refunded = 4,
    Cancelled = 5,
    AuthorizationExpired = 6
}

/// <summary>
/// The payment state PayPal owns for one eShop order: ids and statuses of the hold (authorization),
/// the capture and the refunds. Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    /// <summary>Random per payment; part of every PayPal request id, invoice id and custom id so ids never collide across deployments or databases.</summary>
    public string PaymentKey { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public OrderPaymentStatus Status { get; set; } = OrderPaymentStatus.AwaitingPayment;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Incremented only after a refused authorization attempt; part of the PayPal request id.</summary>
    public int Attempt { get; set; }
    public int ReauthorizeCount { get; set; }
    public string? PaymentMethodId { get; set; }
    public string? LastError { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>Caller-supplied idempotency key.</summary>
    public string CallerKey { get; set; } = string.Empty;
    /// <summary>Sent to PayPal as custom_id so an unknown outcome can be matched.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N");
    public string? RefundId { get; set; }
    public string Status { get; set; } = "PENDING_SUBMISSION";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
