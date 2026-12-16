using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public record OrderItemInput(int CatalogItemId, int Quantity);

public record ShippingAddressInput(
    string Street,
    string City,
    string State,
    string Country,
    string ZipCode);

public class PayOrderCommand
{
    public PayPalCardDetails? Card { get; init; }
    public int? PaymentMethodId { get; init; }
}

public class PaymentDetailsDto
{
    public string Provider { get; set; } = "PayPal";
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreateTime { get; set; }
    public DateTimeOffset? AuthorizationExpirationTime { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public List<OrderRefundDto> Refunds { get; set; } = new();
}

public class OrderRefundDto
{
    public int OrderRefundId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal => UnitPrice * Quantity;
}

public class OrderDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreateTime { get; set; }
    public DateTimeOffset? AuthorizationExpirationTime { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundable { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public PaymentDetailsDto Payment { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
    public List<OrderRefundDto> Refunds { get; set; } = new();
}

public class SavedCardDto
{
    public int PaymentMethodId { get; set; }
    public string? Alias { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class RefundResultDto
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundable { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ReconciliationTransactionDto
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = "UnmatchedPayPal";
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<string> MatchedPayPalTransactionIds { get; set; } = new();
    public string MatchStatus { get; set; } = "UnmatchedEshop";
}

public class ReconciliationSummaryDto
{
    public int TotalPayPalTransactions { get; set; }
    public int MatchedPayPalTransactions { get; set; }
    public int UnmatchedPayPalTransactions { get; set; }
    public int TotalEshopOrders { get; set; }
    public int MatchedEshopOrders { get; set; }
    public int UnmatchedEshopOrders { get; set; }
}

public class ReconciliationReportDto
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
    public List<ReconciliationTransactionDto> PayPalTransactions { get; set; } = new();
    public List<ReconciliationTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> EshopOrders { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedEshopOrders { get; set; } = new();
    public ReconciliationSummaryDto Summary { get; set; } = new();
}

public interface IPaymentService
{
    Task<OrderDto> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<OrderItemInput> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken = default);

    Task<OrderDto> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default);

    Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundResultDto> RefundOrderAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? reason,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderDto>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default);

    Task<SavedCardDto> SaveCardAsync(
        string buyerId,
        PayPalCardDetails card,
        string? alias,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedCardDto>> GetPaymentMethodsAsync(
        string buyerId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentMethodAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationReportDto> GetReconciliationAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
