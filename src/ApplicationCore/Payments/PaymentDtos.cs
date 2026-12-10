using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record OrderItemInput(int CatalogItemId, int Quantity);

public sealed record ShippingAddressInput(
    string? Street,
    string? City,
    string? State,
    string? Country,
    string? ZipCode);

public sealed record AddressInput(
    string? AddressLine1,
    string? AddressLine2,
    string? AdminArea1,
    string? AdminArea2,
    string? PostalCode,
    string CountryCode);

public sealed record CardInput(
    string Name,
    string Number,
    string Expiry,
    string SecurityCode,
    AddressInput? BillingAddress);

public sealed record CreateOrderInput(
    IReadOnlyList<OrderItemInput> Items,
    ShippingAddressInput? ShippingAddress);

public sealed record PayOrderInput(
    CardInput? Card,
    int? PaymentMethodId);

public sealed record RefundInput(
    string IdempotencyKey,
    decimal? Amount);

public sealed record SavedCardView(
    int PaymentMethodId,
    string Brand,
    string Last4,
    string Expiry,
    string? CardholderName,
    DateTimeOffset CreatedAt);

public sealed record RefundView(
    string RefundId,
    string? PayPalRefundId,
    decimal Amount,
    string Currency,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record PaymentView(
    int OrderId,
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
    IReadOnlyList<RefundView> Refunds);

public sealed record OrderLineView(
    int CatalogItemId,
    string ProductName,
    int Units,
    decimal UnitPrice);

public sealed record OrderView(
    int OrderId,
    DateTimeOffset OrderDate,
    decimal Total,
    string Currency,
    string PaymentStatus,
    IReadOnlyList<OrderLineView> Items,
    decimal? CapturedAmount,
    decimal RefundedAmount);

public sealed record ReconciliationTransactionView(
    string? TransactionId,
    string? PayPalReferenceId,
    string? EventCode,
    string? Status,
    string? InitiationDate,
    decimal Amount,
    string Currency,
    string? InvoiceId,
    string? CustomId,
    int? MatchedOrderId,
    string MatchStatus,
    string? MatchedEntity);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<ReconciliationTransactionView> PayPalTransactions,
    IReadOnlyList<ReconciliationTransactionView> EShopOnly,
    int MatchedCount,
    int PayPalOnlyCount,
    int EShopOnlyCount,
    int PagesRead,
    bool IsTruncated,
    string? Note);
