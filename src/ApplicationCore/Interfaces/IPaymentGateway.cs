using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPaymentGateway
{
    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        int orderId,
        string invoiceId,
        decimal amount,
        string currency,
        PayPalCardDetails? card,
        string? vaultId,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task<PayPalReauthorizeResult> ReauthorizeAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task VoidAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string payPalOrderId,
        string captureId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task<PayPalVaultResult> SaveCardAsync(
        PayPalCardDetails card,
        string buyerId,
        string payPalRequestId,
        CancellationToken cancellationToken);

    Task DeleteSavedCardAsync(string tokenId, CancellationToken cancellationToken);

    Task<PayPalSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);
}
