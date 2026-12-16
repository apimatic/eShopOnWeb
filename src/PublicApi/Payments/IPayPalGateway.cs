using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPayPalGateway
{
    Task<PayPalOrderCreatedResult> CreateOrderAsync(
        decimal amount,
        string currency,
        string description,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardDetails? card,
        string? vaultTokenId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string payPalOrderId,
        string captureId,
        decimal amount,
        string currency,
        string customId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string customerId,
        string requestId,
        CancellationToken cancellationToken);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);

    Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);
}
