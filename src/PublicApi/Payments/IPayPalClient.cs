using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalOrderResponse> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken);
    Task<PayPalOrderResponse> AuthorizeOrderAsync(string payPalOrderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);
    Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken);
    Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken);
    Task VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken);
    Task<PayPalRefund> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalVaultPaymentTokenResponse> CreatePaymentTokenAsync(PayPalVaultPaymentTokenRequest request, string requestId, CancellationToken cancellationToken);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);
    Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken cancellationToken);
}
