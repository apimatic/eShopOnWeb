using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record OrderLineInput(int CatalogItemId, int Quantity);

/// <summary>Card details for a one-off payment or for saving a card. Never persisted or logged.</summary>
public class CardInput
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
}

public record PaymentView(
    string Status,
    string Currency,
    decimal Amount,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizedAt,
    string? CardBrand,
    string? CardLastDigits,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    IReadOnlyList<RefundView> Refunds);

public record RefundView(string? RefundId, string Status, decimal Amount, string IdempotencyKey);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(
    int OrderId,
    string Status,
    DateTimeOffset OrderDate,
    decimal Total,
    IReadOnlyList<OrderLineView> Items,
    PaymentView? Payment);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? Description);

public record SavedCardList(IReadOnlyList<SavedCardView> Cards, int TotalItems, bool Truncated);

public record ReconciliationEntry(
    string TransactionId, string? EventCode, string? Status, string? Amount, string? Currency,
    string? Date, int? OrderId, string? Kind);

public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To,
    bool Complete, int Windows, int PagesRead, int PayPalTransactionCount,
    IReadOnlyList<ReconciliationEntry> Matched,
    IReadOnlyList<ReconciliationEntry> PayPalOnly,
    IReadOnlyList<ReconciliationEntry> EShopOnly,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Notes);

public interface IPaymentService
{
    Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> items, CancellationToken ct);
    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct);

    /// <summary>Authorize (hold) the order total. Exactly one of <paramref name="card"/> / <paramref name="paymentMethodId"/>.</summary>
    Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct);
    Task<OrderView> FulfilAsync(int orderId, CancellationToken ct);
    Task<OrderView> CancelAsync(int orderId, CancellationToken ct);
    Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, CancellationToken ct);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public interface ISavedCardService
{
    Task<SavedCardView> SaveAsync(string shopperId, CardInput card, CancellationToken ct);
    Task<SavedCardList> ListAsync(string shopperId, CancellationToken ct);
    Task DeleteAsync(string shopperId, string paymentMethodId, CancellationToken ct);
    /// <summary>True if the id is a saved, not deleted card of this shopper.</summary>
    Task<bool> IsUsableAsync(string shopperId, string paymentMethodId, CancellationToken ct);
}
