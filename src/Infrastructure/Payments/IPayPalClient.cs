using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalOrderResponse> AuthorizeOrderAsync(string paypalOrderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);
    Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken);
    Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken);
    Task<PayPalRefund> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalRefund> GetRefundAsync(string refundId, CancellationToken cancellationToken);
    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalPaymentTokenResponse> GetPaymentTokenAsync(string tokenId, CancellationToken cancellationToken);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);
    Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken);
}
