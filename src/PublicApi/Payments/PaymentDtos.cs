using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineRequest(int CatalogItemId, int Quantity);
public record ShipToAddressRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record CreateOrderPayload(List<OrderLineRequest>? Items, ShipToAddressRequest? ShipToAddress);

public record BillingAddressPayload(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

/// <summary>Card details as received. Never logged, never stored.</summary>
public record CardPayload(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressPayload? BillingAddress)
{
    public override string ToString() => "CardPayload(redacted)";
}

public record PayOrderPayload(CardPayload? Card, string? PaymentMethodId);
public record SavePaymentMethodPayload(CardPayload? Card);
public record RefundPayload(string? IdempotencyKey, decimal? Amount);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record AuthorizationView(string? Id, string? Status, DateTimeOffset? AuthorizedAt, DateTimeOffset? ExpiresAt, int Reauthorizations);
public record CaptureView(string? Id, string? Status, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt);
public record RefundView(string? RefundId, string? Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentView(string? PayPalOrderId, string Currency, decimal Amount, AuthorizationView Authorization, CaptureView Capture,
    string? VoidStatus, decimal RefundedTotal, IReadOnlyList<RefundView> Refunds);
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderView(int OrderId, string BuyerId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);

public record RefundResult(string? RefundId, string? Status, decimal Amount, string Currency, decimal RefundedTotal, decimal RemainingRefundable, string OrderStatus);

public record ReconTransaction(string TransactionId, string? ReferenceId, string? EventCode, string? Status, string? InvoiceId,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt, int? OrderId, bool Matched);
public record ReconEShopEntry(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At, bool WithinReportingLag);
public record ReconPageFailure(DateTimeOffset WindowStart, DateTimeOffset WindowEnd, int Page, string Error);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool IsComplete, int WindowsRequested, int WindowsCompleted,
    int PayPalTransactionCount, int MatchedCount, IReadOnlyList<ReconTransaction> PayPalTransactions,
    IReadOnlyList<ReconTransaction> PayPalOnly, IReadOnlyList<ReconEShopEntry> EShopOnly, IReadOnlyList<ReconPageFailure> Failures);
