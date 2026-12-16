using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class CreateOrderItemCommand
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressCommand
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderCommand
{
    public string BuyerId { get; set; } = string.Empty;
    public List<CreateOrderItemCommand> Items { get; set; } = new();
    public ShippingAddressCommand? ShippingAddress { get; set; }
}

public class PayOrderCommand
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public int? PaymentMethodId { get; set; }
    public PayPalCardDetails? Card { get; set; }
}

public class RefundOrderCommand
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
}

public class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public PayPalTransaction PayPalTransaction { get; set; } = new();
}

public class ReconciliationOrder
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal RefundedAmount { get; set; }
}

public class ReconciliationResult
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransaction> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    public List<PayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrder> UnmatchedOrders { get; set; } = new();
}

public interface IOrderPaymentService
{
    Task<Order> CreateOrderAsync(CreateOrderCommand command, CancellationToken cancellationToken = default);
    Task<Order> PayOrderAsync(PayOrderCommand command, CancellationToken cancellationToken = default);
    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(RefundOrderCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
}

public interface IPaymentMethodService
{
    Task<PaymentMethod> SaveCardAsync(string ownerId, PayPalCardDetails card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethod>> ListAsync(string ownerId, CancellationToken cancellationToken = default);
    Task<PaymentMethod> DeleteAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
}

public interface IReconciliationService
{
    Task<ReconciliationResult> GetReportAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
