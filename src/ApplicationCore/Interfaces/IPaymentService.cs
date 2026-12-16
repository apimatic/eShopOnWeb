using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<OrderDto> CreateOrderAsync(string caller, CreateOrderInput input, CancellationToken cancellationToken = default);
    Task<OrderDto> PayOrderAsync(string caller, int orderId, PayOrderInput input, CancellationToken cancellationToken = default);
    Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundDto> RefundOrderAsync(string caller, bool isAdmin, int orderId, RefundOrderInput input, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderDto>> GetMyOrdersAsync(string caller, CancellationToken cancellationToken = default);
    Task<PaymentMethodDto> SavePaymentMethodAsync(string caller, SavePaymentMethodInput input, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string caller, CancellationToken cancellationToken = default);
    Task DeletePaymentMethodAsync(string caller, int paymentMethodId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
