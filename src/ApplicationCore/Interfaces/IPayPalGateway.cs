using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPayPalGateway
{
    string Currency { get; }

    Task<PayPalAuthorizationInfo> AuthorizeAsync(
        string? existingPayPalOrderId,
        int orderId,
        string paymentReference,
        decimal amount,
        string currency,
        CardDetails? card,
        string? vaultId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureInfo> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationInfo> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationInfo?> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default);

    Task VoidAuthorizationAsync(
        string authorizationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundInfo> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        string? customId,
        string? note,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenInfo> CreatePaymentTokenAsync(
        CardDetails card,
        string customerReference,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PayPalTransactionRecord>> ListTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
