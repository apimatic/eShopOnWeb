using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CardDetails
{
    public string? Number { get; set; }
    /// <summary>"YYYY-MM" (also accepts "MM/YY" and "MM/YYYY").</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    // Card data must never reach a log or an error message.
    public override string ToString() => "CardDetails(redacted)";
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public ShipToAddressRequest? ShipToAddress { get; set; }
}

public class PayOrderRequest
{
    public CardDetails? Card { get; set; }
    public string? PaymentMethodId { get; set; }
    /// <summary>Optional; when present it must equal the order total.</summary>
    public decimal? Amount { get; set; }
    public override string ToString() => "PayOrderRequest(redacted)";
}

public class RefundOrderRequest
{
    /// <summary>Required. Repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
}

public class SaveCardRequest
{
    public CardDetails? Card { get; set; }
    /// <summary>Optional: repeating a request under the same key returns the same saved card.</summary>
    public string? IdempotencyKey { get; set; }
    public override string ToString() => "SaveCardRequest(redacted)";
}

public record RefundInfo(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentInfo(
    string Status, decimal Amount, string Currency,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? CardBrand, string? CardLastDigits, string? StatusDetail, IReadOnlyList<RefundInfo> Refunds);

public record OrderLineInfo(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderInfo(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderLineInfo> Items, PaymentInfo Payment);

public record PaymentMethodInfo(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName);

public record ReconciliationEntry(string? TransactionId, string? EventCode, string? Status, string? Amount, string? Currency,
    string? InitiatedAt, string? InvoiceId, string? CustomField, int? OrderId, string? MatchedBy);

public record EshopOnlyEntry(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset? At);

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when any page or window could not be read: the lists are then partial.</summary>
    public bool Complete { get; set; }
    public int Windows { get; set; }
    public int PagesFetched { get; set; }
    public int PayPalTransactionCount { get; set; }
    public string? LastRefreshed { get; set; }
    public string? Warning { get; set; }
    public List<ReconciliationEntry> Matched { get; set; } = new();
    /// <summary>PayPal knows about it, eShop does not.</summary>
    public List<ReconciliationEntry> PayPalOnly { get; set; } = new();
    /// <summary>eShop recorded it as captured/refunded in the range, PayPal's report has no such transaction.</summary>
    public List<EshopOnlyEntry> EshopOnly { get; set; } = new();
}
