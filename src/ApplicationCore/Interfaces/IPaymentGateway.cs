using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Boundary around PayPal. Implementations own all SDK interaction; the application
/// service owns local state, claims and idempotency.
/// </summary>
public interface IPaymentGateway
{
    Task<AuthorizeResult> AuthorizeAsync(
        int orderId,
        string requestKey,
        decimal amount,
        string currency,
        CardPaymentDetails? card,
        string? vaultId,
        CancellationToken cancellationToken);

    Task<CaptureResult> CaptureAsync(
        string paypalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken);

    Task<ReauthorizeResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken);

    Task<VoidResult> VoidAsync(string authorizationId, CancellationToken cancellationToken);

    Task<RefundResult> RefundAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<SavedCardResult> SaveCardAsync(
        string buyerId,
        CardPaymentDetails card,
        CancellationToken cancellationToken);

    Task DeleteSavedCardAsync(string vaultId, CancellationToken cancellationToken);

    Task<TransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string currency,
        CancellationToken cancellationToken);
}
