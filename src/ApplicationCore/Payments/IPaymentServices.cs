using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPaymentService
{
    Task<OrderView> CreateOrderAsync(CreateOrderCommand command, CancellationToken cancellationToken = default);
    Task<OrderView> PayOrderAsync(int orderId, string buyerId, PayOrderCommand command, CancellationToken cancellationToken = default);
    Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundResultView> RefundOrderAsync(int orderId, string callerId, bool isAdministrator,
        RefundOrderCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
}

public interface IPaymentMethodService
{
    Task<SavedCardView> SaveCardAsync(string ownerId, SaveCardCommand command, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task<bool> DeleteCardAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
}

public interface IReconciliationService
{
    Task<ReconciliationReport> ReconcileAsync(System.DateTimeOffset from, System.DateTimeOffset to,
        CancellationToken cancellationToken = default);
}

public interface IOrderOperationLock
{
    Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default);
}
