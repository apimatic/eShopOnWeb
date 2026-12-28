using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record OrderLineInput(int CatalogItemId, int Quantity);

public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

/// <summary>Card entry. Never persisted, never logged.</summary>
public record CardInput(string? Name, string? Number, string? Expiry, string? SecurityCode);

public record RefundView(string RefundId, string PayPalRefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record PaymentView(
    string? PayPalOrderId,
    string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, string Currency, string? CardDescription,
    IReadOnlyList<RefundView> Refunds);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, string BuyerId, DateTimeOffset OrderDate, string Status, decimal Total, string Currency,
    IReadOnlyList<OrderLineView> Items, PaymentView? Payment);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, string Description, DateTimeOffset CreatedAt);

public record ReconciliationEntry(string? TransactionId, string? PayPalReferenceId, string? EventCode, string? Status, string? Amount, string? Currency,
    string? InitiatedAt, string? InvoiceId, int? OrderId, string Match, string? Note);

public record EShopPaymentEntry(int OrderId, string Kind, string PayPalId, decimal Amount, DateTimeOffset At);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, IReadOnlyList<string> Warnings,
    string? LastRefreshed,
    int PayPalTransactionCount,
    IReadOnlyList<ReconciliationEntry> Matched,
    IReadOnlyList<ReconciliationEntry> PayPalOnly,
    IReadOnlyList<EShopPaymentEntry> EShopOnly);

public interface IPaymentService
{
    // Flow 1
    Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, ShipToInput? shipTo, CancellationToken ct);
    Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct);
    Task<OrderView> FulfilAsync(int orderId, CancellationToken ct);
    Task<OrderView> CancelAsync(int orderId, CancellationToken ct);
    Task<RefundView> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    // Flow 2
    Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, string? idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct);
    Task DeleteSavedCardAsync(string buyerId, string paymentMethodId, CancellationToken ct);
}
