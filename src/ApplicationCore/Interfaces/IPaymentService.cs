using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<PaymentOperationResult<OrderSummary>> PlaceOrderAsync(PlaceOrderCommand command, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<OrderSummary>> PayOrderAsync(PayOrderCommand command, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<OrderSummary>> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<OrderSummary>> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<RefundSummary>> RefundOrderAsync(RefundOrderCommand command, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<List<OrderSummary>>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<ReconciliationReport>> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<PaymentMethodSummary>> SavePaymentMethodAsync(string buyerId, CardInput card, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<List<PaymentMethodSummary>>> GetPaymentMethodsAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<PaymentOperationResult<bool>> DeletePaymentMethodAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
