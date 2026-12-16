using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public class CreateOrderItemCommand
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderCommand
{
    public List<CreateOrderItemCommand> Items { get; set; } = new();
    public Address ShippingAddress { get; set; } = null!;
}

public class CardDetailsCommand
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayOrderCommand
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsCommand? Card { get; set; }
}

public class SaveCardCommand
{
    public CardDetailsCommand Card { get; set; } = new();
    public string? IdempotencyKey { get; set; }
}

public class RefundOrderCommand
{
    public decimal? Amount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Note { get; set; }
}

public class RefundResult
{
    public Order Order { get; set; } = null!;
    public Refund Refund { get; set; } = null!;
}

public class ReconciliationMatch
{
    public PayPalTransaction PayPalTransaction { get; set; } = null!;
    public Order Order { get; set; } = null!;
}

public class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public IReadOnlyList<PayPalTransaction> PayPalTransactions { get; set; } = new List<PayPalTransaction>();
    public IReadOnlyList<ReconciliationMatch> Matched { get; set; } = new List<ReconciliationMatch>();
    public IReadOnlyList<PayPalTransaction> UnmatchedPayPalTransactions { get; set; } = new List<PayPalTransaction>();
    public IReadOnlyList<Order> UnmatchedOrders { get; set; } = new List<Order>();
}

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(string buyerId, CreateOrderCommand command, CancellationToken cancellationToken = default);
    Task<Order> PayOrderAsync(string buyerId, int orderId, PayOrderCommand command, CancellationToken cancellationToken = default);
    Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundResult> RefundOrderAsync(string? buyerId, bool isAdmin, int orderId, RefundOrderCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<PaymentMethod> SaveCardAsync(string buyerId, SaveCardCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethod>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default);
    Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
