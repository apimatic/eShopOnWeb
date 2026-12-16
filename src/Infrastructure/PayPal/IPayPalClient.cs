using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizeOrderResponse> AuthorizeOrderAsync(string orderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResponse> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResponse> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default);
    Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string requestId, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);
    Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken cancellationToken = default);
}
