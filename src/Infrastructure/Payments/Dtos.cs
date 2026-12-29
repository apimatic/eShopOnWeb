using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? AdminArea2, string? AdminArea1,
    string? PostalCode, string? CountryCode);

/// <summary>Card details exist only in memory for the duration of one call; they are never persisted or logged.</summary>
public record CardInput(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);

public record PayCommand(CardInput? Card, string? PaymentMethodId);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record PaymentMethodList(IReadOnlyList<PaymentMethodView> PaymentMethods);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundView(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentView(
    string Currency, decimal Amount, string? PayPalOrderId, string? CardBrand, string? CardLast4,
    string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal? RefundableAmount, IReadOnlyList<RefundView> Refunds);

public record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, string Currency, decimal Total,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);

public record RefundResult(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey,
    decimal RefundedAmount, decimal RefundableAmount, string OrderStatus, bool Replayed);

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public record ReconciliationLine(string Side, string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    string? InitiatedAt, decimal? Amount, string? Currency, decimal? Fee, int? OrderId, string? Match);

public record ReconciliationWindow(DateTimeOffset From, DateTimeOffset To);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool IsComplete,
    IReadOnlyList<ReconciliationWindow> TruncatedWindows, int WindowsQueried, int PayPalTransactionCount,
    int MatchedCount, IReadOnlyList<ReconciliationLine> Matched, IReadOnlyList<ReconciliationLine> PayPalOnly,
    IReadOnlyList<ReconciliationLine> EShopOnly, string Note);
