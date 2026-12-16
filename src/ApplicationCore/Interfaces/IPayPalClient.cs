using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

using Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(decimal amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string paypalOrderId, PayPalCardInput? card, PayPalSavedCardInput? savedCard, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default);
    Task<string> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal? amount, string currency, string invoiceId, string idempotencyKey, string? note, CancellationToken cancellationToken = default);
    Task<PayPalSetupTokenResult> CreateSetupTokenAsync(string buyerId, PayPalCardInput card, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(string buyerId, string setupTokenId, string requestId, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PayPalTransactionInfo>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}

