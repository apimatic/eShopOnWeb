using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderCreated> CreateOrderAsync(
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string description,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalPaymentSource paymentSource,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCapture> GetCaptureAsync(
        string captureId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string? note,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentToken> SaveCardAsync(
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string vaultId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
