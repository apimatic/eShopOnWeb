using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// The payment processor, seen from the application. Every write takes a deterministic request id that the
/// implementation sends as the processor's idempotency key, so a replay of the same request settles an
/// unknown outcome instead of moving money twice.
/// Failures surface as <see cref="PaymentGatewayException"/>; an outcome that could not be settled as
/// <see cref="PaymentOutcomeUnknownException"/>.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>Creates a PayPal order for the amount (intent AUTHORIZE) and puts a hold on the funds.</summary>
    Task<GatewayAuthorizeResult> AuthorizeAsync(GatewayAuthorizeRequest request, CancellationToken cancellationToken);

    Task<GatewayAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    /// <summary>Renews a stale authorization; returns the new authorization (it has a new id).</summary>
    Task<GatewayAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken);

    /// <summary>Captures the authorization in full, as the final capture.</summary>
    Task<GatewayCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken);

    /// <summary>Releases the hold.</summary>
    Task<GatewayAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken);

    Task<GatewayRefund> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken cancellationToken);

    /// <summary>Saves the card in the PayPal vault.</summary>
    Task<GatewayVaultedCard> VaultCardAsync(CardDetails card, string? payPalCustomerId, string merchantCustomerReference, string requestId, CancellationToken cancellationToken);

    /// <summary>Deletes a vaulted card; succeeds when it is gone (including when PayPal no longer knows it).</summary>
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken cancellationToken);

    /// <summary>One page of PayPal's transaction records for a window no longer than <see cref="MaxSearchWindow"/>.</summary>
    Task<GatewayTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken);

    TimeSpan MaxSearchWindow { get; }

    int MaxSearchPageSize { get; }
}

public interface IPaymentSettings
{
    /// <summary>ISO-4217 currency every amount is charged in.</summary>
    string Currency { get; }
}
