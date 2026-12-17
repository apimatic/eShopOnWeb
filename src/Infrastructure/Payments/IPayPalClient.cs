using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalOrderResult> GetOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        string currency,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        string currency,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> GetCaptureAsync(
        string captureId,
        CancellationToken cancellationToken = default);

    Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        string currency,
        decimal? amount,
        string requestId,
        string? reason,
        CancellationToken cancellationToken = default);

    Task<PayPalVaultResult> CreateSetupTokenAsync(
        PayPalVaultCardRequest card,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalVaultResult> CreatePaymentTokenAsync(
        string setupTokenId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PayPalTransactionRecord>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
