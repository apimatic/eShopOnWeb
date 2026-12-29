using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public class CreateOrderBody
{
    public ShipToBody? ShipToAddress { get; set; }
    public List<OrderLineBody>? Items { get; set; }
}

public class ShipToBody
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class OrderLineBody
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PayBody
{
    /// <summary>One-off card payment details (never stored).</summary>
    public CardInput? Card { get; set; }
    /// <summary>Alternatively: the id of one of the caller's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}

public class RefundBody
{
    /// <summary>Caller-supplied idempotency key (required). Same key = same refund.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of whatever is still refundable.</summary>
    public decimal? Amount { get; set; }
}

public record RefundView(string RefundId, string? Status, decimal Amount, string Currency, DateTimeOffset CreatedAt);

public record PaymentView(
    string Status, string Currency, decimal OrderTotal,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? PaymentMethodId, string? FailureReason, IReadOnlyList<RefundView> Refunds);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency, string OrderStatus,
    IReadOnlyList<OrderLineView> Items, PaymentView Payment);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record ReconciliationEntry(string Kind, string? PayPalTransactionId, string? PayPalReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, DateTimeOffset? Date, int? OrderId, string? Note);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsRead, int PagesRead,
    IReadOnlyList<string> FailedWindows, string Note,
    IReadOnlyList<ReconciliationEntry> Matched, IReadOnlyList<ReconciliationEntry> UnmatchedAtEShop, IReadOnlyList<ReconciliationEntry> UnmatchedAtPayPal);
