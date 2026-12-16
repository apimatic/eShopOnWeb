using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default);
    Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);
    Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderItem> items, PlaceOrderAddress? address, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<OrderView> PayOrderAsync(string buyerId, int orderId, PayOrderCommand command, CancellationToken cancellationToken = default);
    Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundResult> RefundOrderAsync(int orderId, string callerId, bool isAdmin, decimal? amount, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
