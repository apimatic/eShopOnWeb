using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalCreateOrderResult> CreateOrderAsync(decimal amount, string currency, string customId,
        string requestId, CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, PayPalCardSource source,
        string requestId, CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency,
        string requestId, CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(string authorizationId, decimal amount,
        string currency, string requestId, CancellationToken cancellationToken = default);

    Task<PayPalVoidResult> VoidAuthorizationAsync(string authorizationId, string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency,
        string customId, string requestId, CancellationToken cancellationToken = default);

    Task<PayPalSavedCardResult> CreatePaymentTokenFromCardAsync(PayPalCardDetails card, string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(string paymentTokenId, string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchResult> GetTransactionsPageAsync(DateTimeOffset startDate, DateTimeOffset endDate,
        int page, int pageSize, CancellationToken cancellationToken = default);
}
