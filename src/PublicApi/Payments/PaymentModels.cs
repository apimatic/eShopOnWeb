using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemRequest(int CatalogItemId, int Quantity);
public record AddressRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PlaceOrderRequest(List<OrderItemRequest>? Items, AddressRequest? ShipToAddress);

public record CardRequestDto(string? Number, string? Expiry, string? SecurityCode, string? Name);
public record PayOrderRequest(CardRequestDto? Card, string? PaymentMethodId);
public record SavePaymentMethodRequest(string? Number, string? Expiry, string? SecurityCode, string? Name);
public record RefundOrderRequest(string? IdempotencyKey, decimal? Amount);

public record PaymentMethodView(string PaymentMethodId, string? Brand, string Last4, string Expiry, string Description, DateTimeOffset CreatedAt);
public record RefundView(string? RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record PaymentView(
    string State, decimal Amount, string Currency, string? PaymentMethodId,
    string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, string? VoidStatus, IReadOnlyList<RefundView> Refunds);

public record OrderView(int OrderId, string BuyerId, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView Payment)
{
    /// <summary>Convenience top-level mirror of <c>payment.state</c>.</summary>
    public string Status => Payment.State;
}

public record FailedWindow(string From, string To, string Error);
public record ReconciledTransaction(string? TransactionId, string? PayPalReferenceId, string? EventCode, string? Status, string? Amount, string? Currency,
    string? InitiatedAt, string? InvoiceId, string? CustomField, int? EshopOrderId);
public record UnmatchedOrder(int OrderId, string State, string Reason, IReadOnlyList<string> PayPalIds);
public record ReconciliationReport(string From, string To, bool Complete, int WindowsSearched, int PagesFetched, int PayPalTransactionCount,
    IReadOnlyList<ReconciledTransaction> PayPalTransactions, IReadOnlyList<ReconciledTransaction> InPayPalNotInEshop,
    IReadOnlyList<UnmatchedOrder> InEshopNotInPayPal, IReadOnlyList<FailedWindow> FailedWindows, string? Note);
