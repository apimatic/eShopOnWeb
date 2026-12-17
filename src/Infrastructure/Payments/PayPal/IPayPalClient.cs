using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string? requestId, CancellationToken cancellationToken);
    Task<PayPalOrderResponse> GetOrderAsync(string orderId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> AuthorizeOrderAsync(string orderId, string? requestId, CancellationToken cancellationToken);
    Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string? requestId, CancellationToken cancellationToken);
    Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string? requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string? requestId, CancellationToken cancellationToken);
    Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string? requestId, CancellationToken cancellationToken);
    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalPaymentTokenRequest request, string? requestId, CancellationToken cancellationToken);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);
    Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, int page, int pageSize, CancellationToken cancellationToken);
}
