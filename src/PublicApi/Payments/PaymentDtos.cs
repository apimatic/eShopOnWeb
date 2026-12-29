using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderItem(int CatalogItemId, int Quantity);

public record ShipToAddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public record PlaceOrderRequest(List<PlaceOrderItem>? Items, ShipToAddressInput? ShipToAddress);

public record PayOrderRequest(CardInput? Card, string? PaymentMethodId);

public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey, string? Note);

public record SaveCardRequest(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);

public record SavedCardView(string PaymentMethodId, string Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string RefundId, string? Status, decimal Amount, DateTimeOffset CreatedAt);

public record PaymentView(
    string State,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    decimal? AuthorizedAmount,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    string? CardBrand,
    string? CardLast4,
    decimal RefundedAmount,
    IReadOnlyList<RefundView> Refunds);

public record OrderView(
    int OrderId,
    string Status,
    decimal Total,
    string Currency,
    DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemView> Items,
    PaymentView? Payment);

public record RefundResult(string RefundId, string? Status, decimal Amount, decimal RemainingRefundable, string OrderStatus);

public record ReconciliationTransaction(
    PayPalTransaction PayPal,
    int? OrderId,
    string? MatchedOn);

public record LocalOnlyRecord(int OrderId, string Kind, string Id, decimal? Amount, DateTimeOffset? At, string Reason);

public record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    int PagesRead,
    string? TruncatedReason,
    string? ReportingAsOf,
    string Note,
    int PayPalTransactionCount,
    int MatchedCount,
    IReadOnlyList<ReconciliationTransaction> Matched,
    IReadOnlyList<ReconciliationTransaction> PayPalOnly,
    IReadOnlyList<LocalOnlyRecord> EShopOnly);
