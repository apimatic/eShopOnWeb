using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}

public sealed class PaymentOperationLock
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Threading.SemaphoreSlim> _locks = new();

    public async System.Threading.Tasks.Task<IDisposable> AcquireAsync(int orderId, System.Threading.CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(orderId, _ => new System.Threading.SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly System.Threading.SemaphoreSlim _semaphore;
        private bool _disposed;

        public Releaser(System.Threading.SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _semaphore.Release();
        }
    }
}

public record ShippingAddressInput(string Street, string City, string State, string Country, string ZipCode);

public record BillingAddressInput(string? Line1, string? Line2, string? City, string? State, string? PostalCode, string? CountryCode);

public record CardInput(string Name, string Number, string Expiry, string SecurityCode, BillingAddressInput? BillingAddress);

public record CreateOrderItemInput(int CatalogItemId, int Quantity);

public record CreateOrderInput(IReadOnlyList<CreateOrderItemInput> Items, ShippingAddressInput? ShippingAddress);

public record PayOrderInput(int? PaymentMethodId, CardInput? Card);

public record RefundInput(decimal? Amount, string? IdempotencyKey, string? Reason);

public record SaveCardInput(CardInput Card, string? Label);

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record RefundDto(
    string RefundId,
    decimal Amount,
    string Currency,
    string Status,
    string IdempotencyKey,
    string? Note,
    DateTimeOffset CreatedAt);

public record OrderDto(
    int OrderId,
    string OrderStatus,
    string PaymentStatus,
    DateTimeOffset OrderDate,
    decimal Total,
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
    decimal RefundableAmount,
    string? LastError,
    IReadOnlyList<OrderItemDto> Items,
    IReadOnlyList<RefundDto> Refunds);

public record RefundResultDto(
    string RefundId,
    int OrderId,
    decimal Amount,
    string Currency,
    string Status,
    string IdempotencyKey,
    string PaymentStatus,
    decimal RefundedAmount,
    decimal RefundableAmount);

public record SavedPaymentMethodDto(
    int PaymentMethodId,
    string Brand,
    string Last4,
    string Expiry,
    string CardholderName,
    string? Label,
    DateTimeOffset CreatedAt);

public record PayPalTransactionReportItem(
    string TransactionId,
    string? Status,
    string? EventCode,
    decimal Amount,
    string Currency,
    decimal? FeeAmount,
    DateTimeOffset? TransactionDate,
    string? InvoiceId,
    string? CustomField,
    string? ReferenceId,
    string? ReferenceIdType,
    int? MatchedOrderId);

public record EshopOrderReportItem(
    int OrderId,
    DateTimeOffset OrderDate,
    string OrderStatus,
    string PaymentStatus,
    decimal Total,
    string Currency,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? CaptureId,
    IReadOnlyList<string> RefundIds,
    IReadOnlyList<string> MatchedTransactionIds);

public record ReconciliationSummary(
    int PayPalTransactionCount,
    int EshopOrderCount,
    int MatchedCount,
    int UnmatchedPayPalCount,
    int UnmatchedEshopCount);

public record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<PayPalTransactionReportItem> PayPalTransactions,
    IReadOnlyList<EshopOrderReportItem> EshopOrders,
    IReadOnlyList<PayPalTransactionReportItem> UnmatchedPayPalTransactions,
    IReadOnlyList<EshopOrderReportItem> UnmatchedEshopOrders,
    ReconciliationSummary Summary);
