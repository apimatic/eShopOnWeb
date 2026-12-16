using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalAuthorizationResult> AuthorizeAsync(PayPalAuthorizeRequest request, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationDetails> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default);
    Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, string idempotencyKey, string? note, string? customId = null, string? invoiceId = null, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(PayPalCardDetails card, string? merchantCustomerId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string tokenId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PayPalTransaction>> ListTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
