using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

// ---- requests

public sealed record OrderItemRequest(int CatalogItemId, int Quantity);

public sealed record ShipToAddressRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);

public sealed record CreateOrderPayload(List<OrderItemRequest>? Items, ShipToAddressRequest? ShipToAddress);

public sealed record CardPayload(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressPayload? BillingAddress);

public sealed record BillingAddressPayload(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

public sealed record PayPayload(CardPayload? Card, Guid? PaymentMethodId);

public sealed record RefundPayload(string? IdempotencyKey, decimal? Amount);

// ---- responses

public sealed record PaymentView(
    string State,
    string Currency,
    decimal Amount,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    string? CardBrand,
    string? CardLastDigits,
    decimal RefundedAmount,
    List<RefundView> Refunds);

public sealed record RefundView(string? RefundId, string? Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public sealed record OrderView(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    List<OrderLineView> Items, PaymentView? Payment);

public sealed record RefundResult(string? RefundId, string? Status, decimal Amount, string IdempotencyKey,
    decimal RefundedTotal, decimal RemainingRefundable, OrderView Order);

public sealed record PaymentMethodView(Guid PaymentMethodId, string Brand, string LastDigits, string Expiry, string Description, DateTimeOffset CreatedAt);

public sealed record ReconciliationEntry(
    string Source,
    string Match,
    int? OrderId,
    string? TransactionId,
    string? InvoiceId,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? At,
    string Note);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    int Windows,
    int PagesRead,
    int PayPalTransactionCount,
    int Matched,
    int NotInEShop,
    int MissingAtPayPal,
    int NotYetVisible,
    List<string> Warnings,
    List<ReconciliationEntry> Entries);
