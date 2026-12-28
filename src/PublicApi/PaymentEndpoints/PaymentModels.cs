using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record OrderItemRequest(int CatalogItemId, int Quantity);
public record ShipToRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record CreateOrderRequestDto(List<OrderItemRequest>? Items, ShipToRequest? ShipTo);

public record CardRequestDto(string? Name, string? Number, string? Expiry, int? ExpiryMonth, int? ExpiryYear, string? SecurityCode, AddressInput? BillingAddress);
public record PayRequestDto(string? PaymentMethodId, CardRequestDto? Card);
public record SavePaymentMethodRequestDto(string? Name, string? Number, string? Expiry, int? ExpiryMonth, int? ExpiryYear, string? SecurityCode, AddressInput? BillingAddress);
public record RefundRequestDto(decimal? Amount, string? IdempotencyKey, string? Reason);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string RefundId, string Status, decimal Amount, DateTimeOffset CreatedAt);
public record PaymentView(
    string State, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, IReadOnlyList<RefundView> Refunds);
public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency, IReadOnlyList<OrderItemView> Items, PaymentView Payment);

public record PaymentMethodView(string PaymentMethodId, string Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);
public record RefundResult(string RefundId, string Status, decimal Amount, decimal RefundableAmount, string OrderState, bool Replayed);

public record ReconRow(string Kind, string? TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency, DateTimeOffset? Date, int? OrderId, string? Detail);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsRead, int PagesRead,
    int PayPalTransactions, int Matched, string? LastRefreshed, IReadOnlyList<string> Errors,
    IReadOnlyList<ReconRow> MatchedRows, IReadOnlyList<ReconRow> PayPalOnly, IReadOnlyList<ReconRow> EShopOnly, IReadOnlyList<ReconRow> Mismatched);
