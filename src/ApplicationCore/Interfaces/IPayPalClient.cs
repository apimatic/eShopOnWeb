using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(string amount, string currency, string customId,
        string invoiceId, PayPalCardDetails? card, string? vaultId, string? storedCredentialUsage,
        string requestId, CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationInfo> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationInfo> ReauthorizeAsync(string authorizationId, string amount,
        string currency, string requestId, CancellationToken cancellationToken = default);

    Task<PayPalCaptureInfo> CaptureAuthorizationAsync(string authorizationId, string amount,
        string currency, string requestId, CancellationToken cancellationToken = default);

    Task<PayPalVoidInfo> VoidAuthorizationAsync(string authorizationId, string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundInfo> RefundCaptureAsync(string captureId, string amount, string currency,
        string requestId, string? customId, string? noteToPayer, CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenInfo> CreatePaymentTokenAsync(PayPalCardDetails card,
        string requestId, CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(string tokenId, string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from,
        DateTimeOffset to, CancellationToken cancellationToken = default);
}
