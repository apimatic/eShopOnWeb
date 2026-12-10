using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The payment provider as the application sees it. Implementations settle ambiguous writes themselves (by replaying
/// with the same idempotency key or re-reading provider state) and throw
/// <see cref="Exceptions.PaymentProviderException"/> for refusals and outages.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>The currency the merchant transacts in (from configuration).</summary>
    string Currency { get; }

    Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken);

    /// <summary>Re-reads the provider order to settle an authorization whose outcome was unknown.</summary>
    Task<AuthorizationResult> FindAuthorizationAsync(string providerOrderId, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken);

    Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId, string requestId,
        string? providerOrderId, CancellationToken cancellationToken);

    /// <summary>Re-reads the provider order for a capture (null if none exists).</summary>
    Task<CaptureResult?> FindCaptureAsync(string providerOrderId, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken);

    Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId,
        string? providerOrderId, CancellationToken cancellationToken);

    Task<VaultedCard> VaultCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken cancellationToken);

    /// <summary>Looks for a card vaulted for <paramref name="customerId"/> that the app does not know yet (settles an unknown vault outcome).</summary>
    Task<VaultedCard?> FindVaultedCardAsync(string customerId, string lastDigits, string expiry, IReadOnlySet<string> knownTokenIds,
        CancellationToken cancellationToken);

    /// <summary>Removes a vaulted card. Succeeds if the provider no longer holds it.</summary>
    Task DeleteVaultedCardAsync(string tokenId, CancellationToken cancellationToken);

    /// <summary>All provider transactions between the two instants, across every page.</summary>
    Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
