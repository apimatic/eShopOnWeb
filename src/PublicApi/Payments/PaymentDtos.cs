using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Surfaced to callers by <c>ExceptionMiddleware</c> with the given HTTP status.</summary>
public class PaymentException : Exception
{
    public PaymentException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;

    public int Status { get; }
}

public class PlaceOrderItem
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderInput
{
    public ShipToAddressInput? ShipToAddress { get; set; }
    public List<PlaceOrderItem>? Items { get; set; }
}

public class PayInput
{
    /// <summary>One-off card. Mutually exclusive with <see cref="PaymentMethodId"/>.</summary>
    public CardInput? Card { get; set; }

    /// <summary>A card the caller saved earlier via <c>POST /api/payment-methods</c>.</summary>
    public string? PaymentMethodId { get; set; }

    /// <summary>Optional: the total the shopper believes they are paying; rejected if it differs from the order total.</summary>
    public decimal? Amount { get; set; }
}

public class RefundInput
{
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }

    /// <summary>Caller-supplied; the same key never refunds twice. May also be sent as the Idempotency-Key header.</summary>
    public string? IdempotencyKey { get; set; }
}

public record PlaceOrderResult(int OrderId, decimal Total, string Currency, string PaymentState);

public record RefundView(string? RefundId, decimal Amount, string Status, string IdempotencyKeyHash);

public class PaymentView
{
    public int OrderId { get; set; }
    public string State { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? VoidStatus { get; set; }
    public string? OperatorNote { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}

public class OrderLineView
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class MyOrderView
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public List<OrderLineView> Items { get; set; } = new();
    public PaymentView Payment { get; set; } = new();
}

public class RefundResult
{
    public string? RefundId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public PaymentView Payment { get; set; } = new();
}

public class SavedCardView
{
    public string PaymentMethodId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    /// <summary>Safe human description, e.g. "Visa ending 1111, expires 2030-12".</summary>
    public string Description { get; set; } = string.Empty;
}

public class SavedCardList
{
    public List<SavedCardView> PaymentMethods { get; set; } = new();
}

public class ReconciliationRow
{
    /// <summary>Matched | PayPalOnly | EshopOnly</summary>
    public string Match { get; set; } = string.Empty;
    public string? TransactionId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? InvoiceId { get; set; }
    public DateTimeOffset? Date { get; set; }
    public int? OrderId { get; set; }
    public string? OrderPaymentState { get; set; }
    public string? Note { get; set; }
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when any window failed, the time budget ran out or the page guard tripped: the report may be missing rows.</summary>
    public bool Complete { get; set; }
    public List<string> Warnings { get; set; } = new();
    public int PayPalTransactionCount { get; set; }
    public int MatchedCount { get; set; }
    public int PayPalOnlyCount { get; set; }
    public int EshopOnlyCount { get; set; }
    public string ReportingLagNote { get; set; } = "PayPal transaction reporting can lag live activity by up to ~3 hours; recent payments may legitimately be missing from PayPal's side.";
    public List<ReconciliationRow> Rows { get; set; } = new();
}
