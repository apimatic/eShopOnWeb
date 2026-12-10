using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<PaymentView> CreateOrderAsync(string buyerId, CreateOrderInput input, CancellationToken cancellationToken = default);

    Task<PaymentView> PayAsync(string buyerId, int orderId, PayOrderInput input, CancellationToken cancellationToken = default);

    Task<PaymentView> FulfilAsync(int orderId, CancellationToken cancellationToken = default);

    Task<PaymentView> CancelAsync(int orderId, CancellationToken cancellationToken = default);

    Task<RefundView> RefundAsync(int orderId, RefundInput input, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);

    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default);

    Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
