using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? Line1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. "US".</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details received from the shopper. Used only to build the PayPal request; never stored or logged.</summary>
public class CardInput
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => nameof(CardInput); // never print card fields
}

public class ShipToInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PlaceOrderRequest
{
    public ShipToInput? ShipTo { get; set; }
    public List<PlaceOrderItemInput>? Items { get; set; }
}

public class PayOrderRequest
{
    /// <summary>One-off card. Exactly one of <c>card</c> / <c>paymentMethodId</c> must be supplied.</summary>
    public CardInput? Card { get; set; }
    public Guid? PaymentMethodId { get; set; }

    public override string ToString() => nameof(PayOrderRequest);
}

public class RefundOrderRequest
{
    /// <summary>Caller-supplied idempotency key; the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Amount to refund in the order currency; omitted = everything still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? Note { get; set; }
}

public class SavePaymentMethodRequest
{
    public CardInput? Card { get; set; }
    public override string ToString() => nameof(SavePaymentMethodRequest);
}

public record PaymentMethodDto(Guid PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, DateTimeOffset CreatedAt);

public record RefundDto(string? RefundId, string Status, decimal Amount, string Currency, DateTimeOffset CreatedAt);

public record PaymentDto(
    string Status,
    decimal Amount,
    string Currency,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    decimal RefundableAmount,
    IReadOnlyList<RefundDto> Refunds,
    string? LastErrorCode);

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderDto(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemDto> Items, PaymentDto Payment);

public record ReconciliationEntry(string? PayPalTransactionId, string? EventCode, string? Status, decimal? Amount,
    string? Currency, string? InvoiceId, string? InitiatedAt, int? OrderId, string Match);

public record EshopOnlyEntry(int OrderId, string Kind, string? PayPalId, decimal Amount, string Currency,
    DateTimeOffset At, bool MaybeReportingLag);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<ReconciliationEntry> Matched,
    IReadOnlyList<ReconciliationEntry> PayPalOnly,
    IReadOnlyList<EshopOnlyEntry> EshopOnly,
    bool Truncated, int PagesFetched, int TotalPagesReported, int TotalItemsReported, string? LastRefreshed);
