using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// The payment provider (PayPal). Every write takes the provider idempotency key(s) to send, so a
/// repeated or resumed request re-sends the same key. Failures surface as <see cref="PaymentException"/>;
/// a write whose outcome could not be confirmed surfaces as <see cref="PaymentErrorKind.OutcomeUnknown"/>.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>ISO-4217 currency all amounts are charged in (from configuration).</summary>
    string Currency { get; }

    Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> ReauthorizeAsync(string authorizationId, PaymentAmount amount, string requestId, CancellationToken cancellationToken);

    Task<CaptureResult> CaptureAsync(string authorizationId, PaymentAmount amount, string requestId, CancellationToken cancellationToken);

    Task<AuthorizationSnapshot> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken);

    Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken);

    Task<RefundResult> RefundAsync(string captureId, PaymentAmount amount, string orderReference, string requestId, CancellationToken cancellationToken);

    /// <summary>Vault a card. <paramref name="customerId"/> is the buyer's provider customer id, or null on their first card.</summary>
    Task<VaultedCard> SaveCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken cancellationToken);

    /// <summary>Delete a vaulted card. Succeeds when the card is already gone.</summary>
    Task DeleteCardAsync(string vaultId, CancellationToken cancellationToken);

    Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
