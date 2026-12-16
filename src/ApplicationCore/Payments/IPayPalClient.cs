using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(PayPalCreateOrderRequest request, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalOrderResult> GetOrderAsync(string paypalOrderId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, string? invoiceId = null, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default);
    Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, string idempotencyKey, string? invoiceId = null, string? customId = null, string? noteToPayer = null, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PayPalTransaction>> GetTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
