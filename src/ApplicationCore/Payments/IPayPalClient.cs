using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalAuthorizationResult> AuthorizeWithCardAsync(
        PayPalCardDetails card,
        decimal amount,
        string currency,
        string orderReference,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> AuthorizeWithVaultIdAsync(
        string vaultId,
        decimal amount,
        string currency,
        string orderReference,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationInfo?> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        string? customId,
        CancellationToken cancellationToken = default);

    Task<PayPalVaultSetupResult> CreateVaultSetupTokenAsync(
        PayPalCardDetails card,
        string? customerId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalVaultTokenResult> CreateVaultPaymentTokenAsync(
        string setupTokenId,
        string? customerId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeleteVaultPaymentTokenAsync(
        string vaultId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PayPalTransactionInfo>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
