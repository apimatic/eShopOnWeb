using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record CardDetails(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressDetails? BillingAddress);

public record BillingAddressDetails(string CountryCode, string? AddressLine1, string? City, string? State, string? PostalCode);

public record PlaceOrderItem(int CatalogItemId, int Quantity);

public record ShipToDetails(string Street, string City, string? State, string Country, string ZipCode);

public record SavedCardView(int PaymentMethodId, string Brand, string LastDigits, string? Expiry, string? CardholderName, DateTimeOffset CreatedAt);

public record RefundView(int RefundId, string Key, decimal Amount, string Currency, string Status, string? PayPalRefundId, DateTimeOffset CreatedAt);

public record PaymentView(
    string State, string Currency, decimal Total,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? CardBrand, string? CardLastDigits, IReadOnlyList<RefundView> Refunds);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, DateTimeOffset OrderDate, string Status, decimal Total, string Currency,
    IReadOnlyList<OrderItemView> Items, PaymentView Payment);

public record ReconciliationMatch(string PayPalTransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    DateTimeOffset? InitiatedAt, int OrderId, string Kind, string? PayPalReferenceId = null);

public record ReconciliationPayPalOnly(string PayPalTransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    DateTimeOffset? InitiatedAt, string? PayPalReferenceId, string? InvoiceId);

public record ReconciliationShopOnly(int OrderId, string Kind, string PayPalId, decimal Amount, string Currency, DateTimeOffset At);

public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, int PayPalTransactionCount, int PagesFetched,
    bool Truncated, IReadOnlyList<ReconciliationMatch> Matched, IReadOnlyList<ReconciliationPayPalOnly> PayPalOnly,
    IReadOnlyList<ReconciliationShopOnly> ShopOnly);

public interface IPaymentService
{
    Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderItem> items, ShipToDetails shipTo, CancellationToken ct);
    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct);

    /// <summary>Authorize (hold) the order total with a one-off card or a saved card.</summary>
    Task<OrderView> PayAsync(string buyerId, int orderId, CardDetails? card, int? savedPaymentMethodId, CancellationToken ct);
    Task<OrderView> FulfilAsync(int orderId, CancellationToken ct);
    Task<OrderView> CancelAsync(int orderId, CancellationToken ct);
    Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, string? reason, CancellationToken ct);

    Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, CancellationToken ct);
    Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct);
    Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken ct);

    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
