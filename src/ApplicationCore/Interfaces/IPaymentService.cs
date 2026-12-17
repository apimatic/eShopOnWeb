using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<CreateOrderResult> CreateOrderAsync(string buyerId, CreateOrderCommand command, CancellationToken cancellationToken);
    Task<PaymentResult> PayAsync(string buyerId, int orderId, PayOrderCommand command, CancellationToken cancellationToken);
    Task<PaymentResult> FulfilAsync(int orderId, CancellationToken cancellationToken);
    Task<PaymentResult> CancelAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundCommand command, CancellationToken cancellationToken);
    Task<IReadOnlyList<MyOrderDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
    Task<SavedPaymentMethodResult> SavePaymentMethodAsync(string buyerId, SaveCardCommand command, CancellationToken cancellationToken);
    Task<IReadOnlyList<SavedPaymentMethodDto>> ListPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken);
    Task DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}
