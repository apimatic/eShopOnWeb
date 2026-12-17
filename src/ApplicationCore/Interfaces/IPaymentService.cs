using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<OrderSummary> CreateOrderAsync(string username, CreateOrderInput input,
        CancellationToken cancellationToken = default);

    Task<OrderSummary> PayOrderAsync(string username, int orderId, PayOrderInput input,
        CancellationToken cancellationToken = default);

    Task<OrderSummary> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<OrderSummary> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundResult> RefundOrderAsync(string username, int orderId, RefundOrderInput input,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderSummary>> GetMyOrdersAsync(string username,
        CancellationToken cancellationToken = default);

    Task<SavedCardSummary> SavePaymentMethodAsync(string username, PayPalCardDetails card,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedCardSummary>> GetPaymentMethodsAsync(string username,
        CancellationToken cancellationToken = default);

    Task<bool> DeletePaymentMethodAsync(string username, int paymentMethodId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationResult> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
