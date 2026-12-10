using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// The payment provider as the application sees it. Every write takes a caller-chosen request id that the
/// implementation sends as the provider's idempotency key, so replaying a write with the same id never moves money
/// twice. Failures surface as <see cref="PaymentException"/>; a write whose outcome could not be settled throws
/// <see cref="PaymentErrorCode.OutcomeUnknown"/> and must be replayed with the same request id.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>ISO-4217 currency all amounts are charged in.</summary>
    string Currency { get; }

    /// <summary>Places a hold for the amount on the card. Never captures.</summary>
    Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken);

    Task<AuthorizationState> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    /// <summary>Renews an authorization whose honor period has passed. Returns the new authorization.</summary>
    Task<AuthorizationState> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId,
        CancellationToken cancellationToken);

    /// <summary>Captures the held funds (final capture).</summary>
    Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId,
        string requestId, CancellationToken cancellationToken);

    /// <summary>Releases the hold. Returns the authorization's status afterwards.</summary>
    Task<AuthorizationState> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken);

    Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string invoiceId, string requestId,
        string? noteToPayer, CancellationToken cancellationToken);

    /// <summary>Vaults a card at the provider. Returns the reusable token and safe display details only.</summary>
    Task<SavedCardResult> SaveCardAsync(CardDetails card, string? providerCustomerId, string requestId,
        CancellationToken cancellationToken);

    /// <summary>Deletes a vaulted card. A card the provider no longer knows counts as deleted.</summary>
    Task DeleteSavedCardAsync(string tokenId, CancellationToken cancellationToken);

    /// <summary>One page of the provider's transaction record. The range must not exceed the provider's limit.</summary>
    Task<ProviderTransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize,
        CancellationToken cancellationToken);

    /// <summary>The widest date range one <see cref="SearchTransactionsAsync"/> call accepts.</summary>
    TimeSpan MaxSearchRange { get; }
}
