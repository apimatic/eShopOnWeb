using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPaymentService
{
    Task<int> CreateOrderAsync(
        string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        ShippingAddressInput? shippingAddress,
        CancellationToken cancellationToken);

    Task<PaymentStateDto> PayAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken);

    Task<PaymentStateDto> FulfilAsync(int orderId, CancellationToken cancellationToken);

    Task<PaymentStateDto> CancelAsync(int orderId, CancellationToken cancellationToken);

    Task<RefundDto> RefundAsync(
        string buyerId,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderSummaryDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);

    Task<SavedCardDto> SaveCardAsync(string buyerId, CardPaymentDetails card, CancellationToken cancellationToken);

    Task<IReadOnlyList<SavedCardDto>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken);

    Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);

    Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);
}
