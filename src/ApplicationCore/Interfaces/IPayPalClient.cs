using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalTransactionSearchResult
{
    public List<PayPalTransactionDetail> Transactions { get; set; } = new();
}

public interface IPayPalClient
{
    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request,
        string? requestId, CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> AuthorizeOrderAsync(string payPalOrderId, PayPalAuthorizeOrderRequest request,
        string? requestId, CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default);

    Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureAuthorizationRequest request,
        string? requestId, CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> ReauthorizePaymentAsync(string authorizationId, PayPalReauthorizeRequest request,
        string? requestId, CancellationToken cancellationToken = default);

    Task VoidAuthorizationAsync(string authorizationId, string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request,
        string? requestId, CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
