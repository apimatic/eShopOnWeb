using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, ShippingAddress? address, CancellationToken ct);
    Task<IReadOnlyList<OrderView>> GetOrdersAsync(string buyerId, CancellationToken ct);

    Task<OrderView> PayWithCardAsync(string buyerId, int orderId, CardDetails card, CancellationToken ct);
    Task<OrderView> PayWithSavedCardAsync(string buyerId, int orderId, int paymentMethodId, CancellationToken ct);
    Task<OrderView> FulfilAsync(int orderId, CancellationToken ct);
    Task<OrderView> CancelAsync(int orderId, CancellationToken ct);
    Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, string? reason, CancellationToken ct);

    Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, string? idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct);
    Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken ct);

    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
